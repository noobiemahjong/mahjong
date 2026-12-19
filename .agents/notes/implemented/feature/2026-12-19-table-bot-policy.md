# Agent Note: 前移 M4 T-1 并引入 TableBotPolicy 牌效策略

Status: implemented — 在 M2.5 阶段引入基于 `ai_dictionary_*.bytes`、听牌与可见剩余张数的 `TableBotPolicy`，并优化 `TableCatalog.Load` 冷加载路径

## Problem

M2.5 T-5 完成后进入手工验收与结算面板联调阶段，默认装配的 `SimpleBotPolicy` 仅保证动作合法、不查 `ai_dictionary_*` 牌效表（10 个 seed / 80 局仅胡 8 局），难以验证真实胡牌、连庄与结算节奏。同时，M4 T-1 的 4 项基线（表冷加载、常驻内存、单次决策 p99、4 Bot 8 局耗时）均可在本地 Core/Session 独立测量，无对 M3 公网服务器的技术依赖；且改动前 `TableCatalog.Load` 全 6 表冷加载中位数为 547.84ms，高于 300ms 目标。

## Decision

1. **前移 M4 T-1 为 M2.5 `T-5b`**：保留 `content/tables/*.bytes` 不变，不升 `rulesVersion`、`contentHash` 或 `ProtocolVersion`。
2. **新增 `TableBotPolicy`（`Mahjong.Core.Bot`）**：实现 `IBotPolicy`，保留 `SimpleBotPolicy` 作为合法基线。仅统计公共可见牌（本座手牌 + 四家副露 + 四家弃牌），不偷看牌墙与他家暗牌，不消费 `BotContext.Random`，不读墙钟，零反射。
3. **评分与剪枝**：对 13 张折算手牌结合 `ai_dictionary_*` 跨花色 2 状态 DP（恰含 1 将最优概率和）、七对 1 向听加分、常规/七对听牌剩余张数加权（死听低于活听）；在调用 `IWinChecker.GetWinningTypes` 前用 `dictionary_*` 的 `HasWin` 最小鬼牌和做零假阴性剪枝，在调用 `GetSevenPairsWinningTypes` 前用 `oddCount <= jokerCount + 1` 剪枝。
4. **动作门槛**：自己回合优先七对自摸 → 普通自摸 → 有益补/暗杠（不拆活听且 `afterKong >= bestDiscard - 0.15`）→ 最优出牌；响应窗口优先有益明杠 → 有益碰（`bestAfterPong > current + 0.001`，贴合 `ai_dictionary` 概率尺度 `0.001–0.05`）→ 过。
5. **默认接线与回放金标兼容**：`LocalSessionFactory`、`NetworkSessionFactory` 默认构造 `TableBotPolicy` 并同步传入 `GameSession` 托管兜底（同时开放可选 `IBotPolicy?` 参数）；`BotPlayerProxy.TurnSkills` 扩展包含 `SkillId.Kong`（`SimpleBotPolicy` 仍忽略）；`ReplayGoldenFinalStateHashTests` 重录 20261031 金标时显式传入 `SimpleBotPolicy` 保持夹具字节不变。
6. **冷加载优化**：`TableCatalog.LoadWinRows`/`LoadAiRows` 移除正常热路径上约 51.4 万次 `reader.Label = $"{path} (key {key})"` 字符串插值，改为异常路径按需拼装；`ReadWinRow` 在 `winningRankCount == 0` 时复用 `Array.Empty<int>()`。

## Alternatives considered

- **等待 M3 收口后再做 M4 T-1**：无技术阻塞，且会让 M2.5 T-6/T-7 手工验收长期面对 10% 胡牌率的随机弃牌 Bot。
- **直接替换 `SimpleBotPolicy` 内部实现**：会破坏既有固定序单测与 `20261031.mjr` 金标夹具；保留为合法基线成本极低且职责清晰。
- **重写 `content/tables/*.bytes` 或压缩表格式**：触碰红线并使现有金标与回放全部失效；仅消除热路径字符串插值即已把全 6 表冷加载中位数从 547.84ms 降至 278.70ms。

## Consequences

- 4 项基线全部达标：ai 3 表冷加载中位数 100.95ms（全 6 表 278.70ms）≤ 300ms；常驻 `WorkingSet64` 115.65MB（托管 65.49MB）≤ 250MB；Release 下 10k 次 `TableBotPolicy.Decide` median 16.5µs / p99 167.6µs ≤ 1ms；4 Bot 8 局平均 27.25ms / 最大 65.10ms ≤ 5s，10 个 seed（80 局）胡牌率由 10.0% 提升至 100.0%。
- 同构架构、镜像端与回放格式零变更；`SimpleBotPolicy` 与 `20261031.mjr` 金标完全兼容。
- 后续 M2.5 T-7 执行 AOT 导出冒烟时顺带覆盖 `TableBotPolicy` 在 NativeAOT 下的运行验证。
