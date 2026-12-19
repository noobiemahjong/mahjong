# T-5b Bot 牌效与基线优化（前移自 M4 T-1）

状态：已完成
依赖：[T-5](T-5-对局动效层.md)
对应 master：[M2.5](../M2.5-UI成品化.md)　来源规格：[M4 实施规格 T-1](../M4-实施规格.md#t-1-bot-基线测量与优化)
验收：L1（`dotnet build Mahjong.sln -warnaserror`、`dotnet test Mahjong.sln` 全量通过）+ 4 项基线前后对比达标。决策理由见 [Note](../../../.agents/notes/implemented/feature/2026-12-19-table-bot-policy.md)。

## 1. 依据与范围

- 不修改 `content/tables/*.bytes`，不升 `rulesVersion`、`contentHash` 或 `ProtocolVersion`。
- 保留 `SimpleBotPolicy` 作为合法基线与回放金标兼容，新增 `TableBotPolicy`（`Mahjong.Core.Bot`）接入默认会话工厂与托管兜底。
- 先测 4 项基线，再优化 `TableCatalog.Load` 与实现 `TableBotPolicy`，复测对比并固化单测与基准测试。

## 2. 判据

- C1：`ai_dictionary_*` 冷加载 3 次独立新进程中位数 ≤ 300ms。
- C2：加载后强制 GC 的 `Process.WorkingSet64` ≤ 250MB。
- C3：`TableBotPolicy.Decide` 10,000 次真实发牌局面采样 p99 ≤ 1ms。
- C4：4 Bot 8 局全自动端到端耗时 ≤ 5s，同 seed 确定性一致，胡牌率高于 `SimpleBotPolicy`。
- C5：策略不偷看牌墙/他家暗牌、不消费 `Random`、不改 `GameState`、所有非「过」动作经 `ICardAndSkillVerifier` 校验。

## 3. 四项基线前后对比（Release, net10.0）

| 指标 | 目标 | 改动前（基线） | 改动后（优化后） | 结论 |
|---|---|---|---|---|
| 冷加载（仅 3 张 ai 表，3 新进程中位数） | ≤ 300ms | 100.95ms（98.61 / 100.95 / 104.42） | 100.95ms（表结构与解码逻辑不变） | 达标 |
| 冷加载（全部 6 张表 `TableCatalog.Load`） | ≤ 300ms | 547.84ms（533.97 / 547.84 / 554.10） | 278.70ms（269.30 / 278.70 / 293.35） | 达标 |
| 常驻内存（6 表存活，`WorkingSet64`） | ≤ 250MB | 127.48MB（托管 72.55MB） | 115.65MB（托管 65.49MB） | 达标 |
| 单次决策（10k 采样） | p99 ≤ 1ms | `SimpleBotPolicy`: median 0.8µs / p99 1.7µs | `TableBotPolicy`: median 16.5µs / p99 167.6µs（剪枝前 58.5µs / 542.6µs） | 达标 |
| 4 Bot 8 局（10 seeds） | ≤ 5s | `SimpleBotPolicy`: avg 26.28ms / max 48.71ms，胡牌 8/80（10.0%） | `TableBotPolicy`: avg 27.25ms / max 65.10ms，胡牌 80/80（100.0%） | 达标 |

## 4. 实施记录

- 2026-12-19：独立测量改动前 4 项基线，定位 `TableCatalog.Load` 全 6 表超 300ms 的根因为正常路径 514,044 次 `reader.Label` 字符串插值。
- 2026-12-19：优化 [TableCatalog.cs](../../../src/Mahjong.Core/Content/Tables/TableCatalog.cs) 移除正常路径字符串插值并复用 `Array.Empty<int>()`；新增 [TableBotPolicy.cs](../../../src/Mahjong.Core/Bot/TableBotPolicy.cs)（含零假阴性听牌前置剪枝、`ai_dictionary_*` 2 状态 DP、七对 1 向听加分、活/死听权重与有益碰/杠门槛）。
- 2026-12-19：接线至 [PlayerProxies.cs](../../../src/Mahjong.Session/Sync/PlayerProxies.cs)、[GameSession.cs](../../../src/Mahjong.Session/GameSession.cs)、[LocalSessionFactory.cs](../../../src/Mahjong.Session/LocalSessionFactory.cs)、[TcpSessionHostOptions.cs](../../../src/Mahjong.Session/Network/TcpSessionHostOptions.cs)；[ReplayGoldenFinalStateHashTests.cs](../../../src/Mahjong.Tests/Session/Replay/ReplayGoldenFinalStateHashTests.cs) 显式传入 `SimpleBotPolicy` 保持金标夹具兼容。
- 2026-12-19：新增 [TableBotPolicyTests.cs](../../../src/Mahjong.Tests/Bot/TableBotPolicyTests.cs) 与 [TableBotPolicyBenchmarkTests.cs](../../../src/Mahjong.Tests/Bot/TableBotPolicyBenchmarkTests.cs)；复测全部 4 项指标达标。
- 偏差说明：`PongMinGain` 按 `ai_dictionary` 实测分值尺度（0.001–0.05）从初稿 `0.05` 调整为 `0.001`，使有益碰（如散牌碰风对 `+0.0288`）能够正确触发。
