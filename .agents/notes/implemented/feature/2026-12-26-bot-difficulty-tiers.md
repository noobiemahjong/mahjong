# Agent Note: Bot 三档难度与规则感知强化策略

Status: implemented — 已全链路落地于 `Mahjong.Core`、`Mahjong.Session`、`Mahjong.Server` 与 `Mahjong.Client`（含单机/局域网/公网建房与回放）

## Problem

当前默认对局策略 `TableBotPolicy` 只有单一强度，既无法给休闲玩家提供更温和的对手，也没有利用本规则的十三幺做牌、12 张落地承包防守、残局放明杠/抢杠防守、听牌番型 EV 与首轮跟庄能力。同时十三幺在旧策略下仅在“已胡或打出 1 张即听”时触发，只要还差 1–2 步便会被当成孤张废牌打掉；而无护栏地强追十三幺或七对又会拖慢普通胡牌速度、降低整体胜率。

## Decision

在 `Mahjong.Core.Bot` 中新增 `BotDifficulty : byte { Easy = 0, Normal = 1, Hard = 2 }`，并在 `TableBotPolicy` 构造函数末尾新增可选参数 `difficulty = BotDifficulty.Normal`（非法值抛 `ArgumentOutOfRangeException`），三档保持严格确定性、不消费 `BotContext.Random`、不改 `content/tables/*.bytes`：

- `Easy`：确定性弱化版——仅使用静态 `ai_dictionary_*` 查表分与基础听牌种数加分，不统计桌面可见余张、不区分活听/死听、不做七对/十三幺引导，合法碰/杠直接执行；增加 `HasNonJokerAfterPong` 护栏，防止碰出第 4 副露后手牌全为鬼牌（校验器禁打鬼牌且碰后不可自摸）导致无合法弃牌死局。
- `Normal`：与既有 `TableBotPolicy` 行为完全一致（200 场 66,918 次决策逐条核对零差异），保持回放金标与旧默认调用 100% 兼容。
- `Hard`：继续以 `ai_dictionary_*` 五花色两状态 DP 为主体估分，在此基础上叠加规则感知增强：
  1. 十三幺高门槛顺势做牌：仅无副露 13 张且 `shanten13` 为 1 或 2 时介入；1 向听要求 `Wall.Count >= 12` 且缺张绝张数不超剩余鬼牌，2 向听要求 `Wall.Count >= 50`、无绝张且 `dpScore < 2.5`，分值封顶远低于活听 `100+`；
  2. 精确 1 向听活进张搜索（利用常驻 `dictionary_*` 的 `TryGetWinRows`）：对非听牌且非 2+ 向听的 13 张手牌，枚举仍有余张（`4 - visibleCounts[t] > 0`）的候选摸牌（数牌取已有 rank ±2、字牌取已有 rank、加有效鬼牌），通过预计算各花色弃 1 张的最优 `(discNoPair, discWithPair)` 快速判定是否存在弃牌使 `S + t - d` 满足常规听牌（`minJokersToWin <= j' + 1`）或七对听牌（`oddCount' - j' <= 1`）；精确 1 向听层按 `15.0 + live1ShantenCopies * 0.45 + tableScore` 分层（严格高于 2+ 向听、严格低于活听 `100+`，天然跨 13 张与碰/杠后 10 张同尺度），2+ 向听仍沿用 `ai_dictionary_*` 静态概率；
  3. 听牌无鬼与番型 EV 加权：活听时若当前 `jokerCount == 0` 且听牌非鬼牌，常规基础倍率 `1.35`（摸鬼 `1.0`）；七对倍率无鬼 `2.0` / 有鬼 `1.45`；十三幺倍率 `4.0`；
  4. 特殊牌型护盾与明杠校准：七对 1 向听或激活的十三幺做牌期，仅当碰/杠后直接达到活听时才碰/杠；`Hard` 明杠/暗杠保护不从活听倒退回未听、也不从 1 向听倒退回 2+ 向听（容忍度 `HardKongTolerance = 0.8`）；
  5. 本规则风险防守与轻量首轮跟庄：对手 ≥ 3 副露时避开活张生牌（`-0.35`）；残局（`Wall.Count <= 20`）对桌面仅见本座 1 张的牌施放明杠风险小罚（`-0.03` 至 `-0.06`）；残局（`Wall.Count <= 22`）已活听时放弃易被抢杠的补杠；闲家首轮遇近似等价废牌时顺手跟庄（`+0.03`）。

## Alternatives considered

- **用上游 `majiang_algorithm` 新代码或新表替换**：上游仓库 2026 年维护集中在多语言移植与工程化，核心表与 `AIUtil` 自 2018 年以来无算法升级，且现有 `.bytes` 绑定金标 fixture 与 `contentHash`。
- **用 1 步标准替换向听（`8 - 2*m - min(t, 4-m) - p - j`）替换 `Hard` 的 `ai_dictionary_*` DP**：1,200 场独立 seed 实测中，早中期搭子饱和时该公式无法区分两面搭子与孤张风牌，导致 `Hard` 拆两面留孤张，听牌次数下降 19%、场均净胜分暴跌至 `-6.72 ± 0.46`（相对 `Normal` 约 -15σ），因此放弃。
- **用 `dictionary_*.WinRow.NeedJoker` 直接换算常规向听**：该字段为“只加不弃”语义，会把多余散牌全部补成面子，高估常规牌向听并诱使 `Hard` 疯追七对（七对占比暴涨至 12.64%、胡牌率掉至 20.83%），因此放弃。
- **保留七对 2 向听强追与单张活张重加权**：600 seeds duplicate 2v2 消融证明其显著拖累整体得分（`-0.718 ± 0.307`，`t = -2.34`），因此移除。
- **为 `Easy` 档引入随机失误**：违背策略确定性与不消费 `BotContext.Random` 的契约，因此改用能力裁减实现弱化。

## Consequences

- **全链路接入**：`BotDifficulty` 作为可选末尾字段并入 `MatchRules`（缺省 `Normal`，非法值抛 `ArgumentOutOfRangeException`），复用 `MatchRulesCodec`（新增 `botDifficulty` 键，缺失自动回退 `Normal`）、`ReplayFormat.SettingsKeyCount`（增至 `10`）、`ReplayHeader.SettingsKeyRank`、`LocalSessionFactory`/`NetworkSessionFactory`（单机、联机空位 Bot 与断线托管统一使用 `rules.BotDifficulty`）、`ClientSettingsData.MatchBotDifficulty`（向后兼容旧 `settings.json`）、`Mahjong.Server` `MatchRulesDto` 与 `Mahjong.Client` `PublicMatchRulesDto` / `MatchRulesSelector` 第 5 行「难度」（简单/普通/困难），不改动 `contentHash`、`ProtocolVersion` 与 `RulesVersion`。
- **单机/联机与 UI 验证**：`Mahjong.Client` 0 警告 0 错误，`Mahjong.Tests` 非 Benchmark 全量 **1,593 / 1,593 通过**（含 `MatchRules` 校验、`MatchRulesCodec` 往返与旧键回退、`ClientSettingsData` 持久化、`LocalSessionFactory` 与 `NetworkSessionFactory` 难度一致且三档结果不同、`ServerWebApp` `POST/GET /rooms` 携带/默认/非法 `botDifficulty`）。
- **1,200 场（9,600 独立局，流局 0 局，每难度 1,600 座位场次，seeds `2026122600..2026123799`）混合对战实测**：
  - `Easy`：平均 `0.0836 ms` / P95 `0.2382 ms`，胡牌 `24.32% (3,113)`，头名 `23.12% (370)`，场均净胜分 `-0.72 ± 0.51`，包罚 `84`（抢杠 38 / 杠爆 34 / 12 张 12），七对 `0.93%`；
  - `Normal`：平均 `0.0894 ms` / P95 `0.2436 ms`，胡牌 `24.59% (3,147)`，头名 `23.75% (380)`，场均净胜分 `-0.77 ± 0.52`，包罚 `90`（抢杠 30 / 杠爆 37 / 12 张 23），七对 `2.61%`；
  - `Hard`：平均 `0.1502 ms` / P95 `0.3820 ms`，胡牌 `26.09% (3,340)`，头名 `28.12% (450)`，场均净胜分 `+1.50 ± 0.55`（相对 `Normal` `+2.27`），包罚 `77`（抢杠 41 / 杠爆 22 / 12 张 14），七对 `3.86%`，无鬼自摸 `14.01%`，十三幺 `0.03% (1)`。
- 精确 1 向听活进张搜索只在 1 向听分层介入，既保留了 `ai_dictionary_*` 在 2+ 向听的多步牌效优势，又让 `Hard` 在胡牌率、整场头名率、场均净胜分、防守减罚与特殊番型上全面压过 `Normal`（且 `Normal` 与 `Easy` 行为零改动）。
