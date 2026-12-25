# Agent Note: 可配置广东麻将玩法（D29）

Status: implemented — 支持无鬼/翻鬼/固定红中鬼/固定白板鬼、136/108/112 牌池、4/8/16 局、0/2/4/6/8 马，并在单机开始与局域网建房时设置。

## Problem

仓库此前只有一套写死在 `content/rules.json` 的固定红中鬼、136 张、8 局、4 马规则，无法在不改内容文件和不破坏 `contentHash` 的前提下让玩家在单机或局域网房间里选择不同广东麻将玩法组合。翻鬼模式（`JokerMode.FlipIndicator`）也只在枚举里预留，未接入发牌、同步、Bot 与界面。

## Decision

1. 新增不可变值记录 `Mahjong.Core.Rules.MatchRules`（鬼牌模式、牌池 `Standard136`/`NoHonors108`、总局数 1–16、翻马 0–16）与 `MatchRulesCodec`（同时用于 `Welcome.Settings` 与 `ReplayHeader.Settings` 的 5 个键）。缺省键自动回退至 `MatchRules.FromContent(content)`，保持既有默认配置与 `contentHash` 不变。
2. 牌池 `NoHonors108` 默认只含万/筒/条 108 张；若鬼牌为固定红中鬼或固定白板鬼，自动加回对应 4 张鬼牌（实际 112 张）；无鬼与翻鬼保持纯 108 张。`GameState.Deal` 与 `DealUnknown` 同步支持自定义牌池长度与物理牌集。
3. 翻鬼模式在每局四家起手 13 张揭示完毕、庄家摸第 14 张之前，由权威端调用 `GameState.TryFlipJokerIndicator` 从牌墙头部翻 1 张指示牌移入公共揭示区 `Revealed[0]`，通过新增的 `RevealReason.JokerIndicator = 8` 公开同步；同花色下一张（9→1、北→东、白→中）为本局单鬼。胡牌翻马顺延追加在 `Revealed[1..]`，表现层只通过 `OnHorseRevealed` 展示马牌，不混入指示牌。
4. 为避免翻鬼跨局失效，`ICardAndSkillVerifier` 暴露当前局 `Joker`，`TableBotPolicy` 支持动态校验器提供器与牌池过滤，并把 `state.Revealed` 计入可见牌；`LocalUiPlayerProxy`/`BotPlayerProxy`/`LanUiPlayerProxy` 的抢杠胡谓词改为动态读取当前局鬼牌。
5. `GameState.MaxRoundNo` 与 `ReplayFormat.MaxRounds` 提升至 16，`ReplayFormat.SettingsKeyCount` 提升至 9，`RulesVersion` 从 6 升至 7；`ProtocolVersion` 保持不变（沿用 3）。
6. 客户端新增公共 `MatchRulesSelector`（纯 C# 动态构建、AOT 安全），挂在单机开始弹窗与局域网建房面板，持久化至 `ClientSettingsData`；牌桌左上角新增本局鬼牌/翻鬼指示徽标，剩余局数与回放选局下拉框按实际局数计算。

## Alternatives considered

- 为每种组合新增一份 `content/rules.*.json`：组合数为 4×2×3×5=120，维护与 `contentHash` 校验成本极高，且仍不支持用户自由搭配。
- 翻鬼在权威端额外广播一条新 `SyncTag.JokerIndicator` 标量：会打破 `SyncTag` 闭集并重复表达牌面身份；复用 `CardReveal` + `RevealReason.JokerIndicator` 更符合 D25「牌面身份唯一由 `CardReveal` 承载」的约束。
- 改动 `NetworkLobby.tscn` 塞入玩法选择器：需依赖编辑器/MCP 重构场景树；在 `CreatePanel` 的 `VBoxContainer` 内动态挂载 `MatchRulesSelector` 零 `.tscn` 风险且自动撑高居中。

## Consequences

- `RulesVersion` 升至 7，旧版 `rulesVersion=6` 回放被拒播；金标夹具 `20261031.mjr` 仅更新 Header 的两处版本号字节（Body 与终态哈希不变）。
- `docs/DESIGN.md` 新增 D29 决策行与推论；后续若新增玩法项（如吃牌/点炮），需评估 `RulesVersion` 与新协议动词。
- 单机/联机/观战/回放共用同一套 `MatchRules` + 同构 `GameSession` + `TableViewProjection`，无第二套规则分支。
