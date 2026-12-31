# Agent Note: 抢杠宣告前置、专属按钮与语音

Status: implemented — 改善抢杠时的牌桌可读性与反馈区分度。

## Problem

他家补杠触发抢杠窗口前，`ExecuteSelfKong` 仅对被补杠手牌槽位执行 `SyncReveal` 而未触发任何副露表现或杠特效，玩家在牌桌上未看到他家杠牌即弹出「胡」按钮；同时抢杠与自摸共用「胡」按钮贴图与 `SelfDrawn.mp3` 语音，玩家容易误判发生原因。

## Decision

1. 在 `IPresentationSink` 新增默认方法 `OnSupplementKongDeclared(byte seat, Tile tile)`，在 `GameSession.Flow.cs` 的 `ExecuteSelfKong` 中、`if (_robbingKong)` 打开抢杠窗口之前发出；不改动协议帧、同步原语、计分、补牌或 `GameState` 结算时机。
2. 客户端（`LocalGame`、`LanGame`、`ReplayView`）在收到 `OnSupplementKongDeclared` 时暂存 `_pendingSupplementKong`，经 `TableViewProjection.Project` 将对应碰副露投影为待定补杠（第 4 张标记 `IsWinning`）并同步从手牌区与 `handCount` 中隐藏该张，同时在单机/联机播放「杠」特效与语音并短暂停顿；若无人抢杠而落入 `OnMeld(MeldKind.KongSupplement)`，则清除暂存并跳过重复播效；若被抢杠或局起/局末则直接清除。
3. 在 `TableViewState` 增加 `IsRobbingKongPrompt`，处于 `DecisionKind.RobbingKongResponse` 时 `Table.ApplyActions` 将 `Win` 按钮贴图切换为新增的 `content/art/skills/ui_button_skill_rob_kong.png`，状态行明确提示谁补杠了哪张牌。
4. 在 `SkillVoiceKind` 新增 `RobKong = 3` 映射至 `audio/voice/{male,female}/skills/RobKong.mp3`（MiniMax `speech-2.6-hd` 基于既有男女声素材克隆生成），并把 `TableAnimationQueue` 中 `SkillFxKind.RobKong` 的语音切至 `SkillVoiceKind.RobKong`。

## Alternatives considered

- **在开抢杠窗口前直接调用 `CommitSupplementAt`**：会改变 `GameState`、`StateHash`、回放与既有抢杠单测口径，且被抢杠时需额外回滚副露与状态，因此放弃。
- **在 `Table.tscn` 新增独立 `RobKong` 按钮节点**：需要改动场景文件与 `InputRouter` 绑定；复用 `Win` 按钮并按 `IsRobbingKongPrompt` 切换 `TextureNormal` 改动最小且不改变 `CommandVerb.Win` 协议映射。
- **火山引擎 Seed TTS 3.0 音色克隆**：调用 `/api/v3/tts/voice_clone` 需开通单独的「音色槽位」（`volc.megatts.timbre`），单槽位成本过高，因此改用 MiniMax 声音复刻生成男女 `RobKong.mp3`。

## Consequences

- `ProtocolVersion`、`RulesVersion` 与 `contentHash` 均不变，既有回放与 7 端同构对拍保持兼容。
- 玩家在抢杠窗口打开前能清楚看到补杠牌落地及「杠」演出，窗口期间按钮明确显示「抢杠」，抢杠胡成播放「抢杠」特效与专属男女语音。
- `IPresentationSink` 回调数量由 13 增至 14，`content/audio/manifest.json` 注册音轨数由 84 增至 86。
