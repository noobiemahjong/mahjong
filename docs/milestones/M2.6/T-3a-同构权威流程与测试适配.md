# T-3a：同构权威流程实现与既有规则回归测试两步桥接适配

状态：见任务表
依赖：[T-2](T-2-同构同步原语与驱动接缝.md)
对应 master：[M2.6](../M2.6-同构架构重构.md)
验收：L1（`dotnet build Mahjong.sln -warnaserror`、`dotnet test Mahjong.sln` 0 失败）；C1–C7 全过。

## 1. 目标

实现同构流程引擎 `IsomorphicGameSession` 的权威运行路径（Authority 模式），使用成对 `ISyncChannel` API、每座独立 `IPlayerProxy`、`KongSkill.CommitSupplementAt` 显式补杠槽位与「恒开窗 + 服务端隐式自动 Pass」驱动完整 8 局规则，并通过两步桥接适配器复用既有规则回归测试验证规则行为 100% 等价。

## 2. 冻结旧类与既有回归测试两步桥接策略

- **冻结旧 `GameSession` 保编译**：T-3a..T-6 期间既有 `GameSession` 冻结不变，新流程在 `IsomorphicGameSession` 中演进，T-7 清理旧类并沿用 `LocalSessionFactory` 替换内部实现。
- **两步桥接适配旧测试**：既有规则回归测试（如 `RobbingKongFlowTests` 与 `SessionTestSupport` / `IntegrationSupport` 的策略函数）按旧模型把自摸（`RequestKind.Win`）与出牌（`RequestKind.Discard`）拆成两次询问。`IsomorphicProxyTestAdapter` 在单一 `AskTurnAction` 回调内做显式两步桥接：若当前手牌可自摸，先调旧 policy(Win)，返回 `Win`/`Kong` 直接提交；若返回 `Pass`，再调旧 policy(Discard) 并提交结果。通过该确定性桥接，直接复用既有核心规则回归用例，无需推倒重写。

## 3. 权威模式 `RunGameLoop` 与流程契约

1. **首局起庄**：经 `TrySyncValue(SyncTag.Banker, authorityBanker, out banker)` 同步随机庄家。
2. **发牌与摸牌**：
   - 权威执行 `state.Deal(_rng, banker)` 后，通过 `TrySyncReveal(Hand, seat, slot, tile, Deal, privateViewerSeat: seat, out _)` 为四座揭示各自 13 张手牌；
   - 正常摸牌与杠尾补牌通过 `TrySyncReveal(Hand, seat, lastSlot, drawn, Draw, privateViewerSeat: seat, out _)` 私密揭示；
   - **不下发未摸牌墙牌序**：牌墙仅在摸牌与中马翻牌时按正常流程揭示。
3. **单一回合决策点 `AskTurnAction(seat)`**：
   - 递增 `decisionId`，锚定 `startTick = Tick`、`deadlineTick = startTick + TurnTimeoutTicks`；
   - 权威轮询 `proxies[seat].TryPollSubmission(decisionId, out cmd)`，到达 `deadlineTick`（由服务端 tick 计时器驱动）则确定性选出槽位升序第一张合法牌自动出牌；
   - 裁决后通过 `TrySyncAnswer(decisionId, answer, out resolved)` 发布唯一 `ActionAnswer(decisionId, seat, verb, slot)`，并按动作先揭示再执行：
     - `Discard`：公开 `TrySyncReveal(Hand, seat, slot, tile, Discard, privateViewerSeat: null, out _)` → `state.Discard(seat, slot)`；
     - `Win`（自摸/七对）：公开揭示赢家全部暗手牌 → 五步结算（中马经公开 `TrySyncReveal` 揭示马牌）；
     - `Kong`（暗杠/补杠）：若为补杠，确定补杠槽位 `slot` 并写入 `ActionAnswer.Slot`，先公开揭示第 4 张牌并进入抢杠响应点；若未被抢杠，调用 `KongSkill.CommitSupplementAt(state, player, slot)` 显式升级对应碰并补牌私密揭示；暗杠则公开揭示 4 张手牌后执行 `KongSkill.Commit` 并补牌私密揭示。
4. **恒开窗 + 服务端隐式自动 Pass（弃牌与抢杠响应点）**：
   - 每次弃牌或补杠后无条件递增 `decisionId` 进入并发响应点；
   - 权威在进入同拍用 `CardAndSkillVerifier`（或抢杠胡判定）检查其余三座：无合法动作座位内部直接标记 `Pass`（不等待提交）；全桌无候选时当拍 0 额外 tick 直出 `ActionAnswer(decisionId, NoSeat, Pass, 0)`；有候选时仅等待候选座位提交或 `ResponseTimeoutTicks` 到期，按既定仲裁键裁决并发布唯一 `ActionAnswer`（胜者非 `Pass` 时先公开揭示其参与副露/抢杠的手牌再执行 `Commit`）。
5. **座位状态机与托管**：保留 `Online` / `Grace` / `Bot` / `Offline`、`ScanGraceDeadlines`（30s 宽限到期切 `BotPlayerProxy` 并发布 `SeatControl`）与 `ResumeSeat`（切回原代理并重置当前未决决策 deadline）。

## 4. 判据 C1–C7

| 编号 | 判据 |
|---|---|
| C1 | `IsomorphicGameSession`（Authority 模式）仅依赖成对 `ISyncChannel`、每座 `IPlayerProxy`、`IPresentationSink` 与 `Core`，零 `RequestOpened`/`RequestClosed` |
| C2 | 自己回合为单一 `AskTurnAction`，响应窗口恒开窗且无候选时当拍 0 延迟产出 `ActionAnswer(Pass)` |
| C3 | 补杠通过 `ActionAnswer.Slot` 走 `KongSkill.CommitSupplementAt` 显式升级，不依赖 `DrawnTile` 猜测 |
| C4 | 经两步桥接适配器接入既有规则回归测试（含 `RobbingKongFlowTests`、承包/连庄/跟庄/中马/七对/流局/超时），100% 通过 |
| C5 | 4 Bot 确定性测试：同 seed 两遍运行得到完全相同的 `StateHash.Compute` 与逐条 `SyncRecord` 序列 |
| C6 | 座位 `Grace` → `Bot` 接管与 `ResumeSeat` 交还状态机单测全过 |
| C7 | 既有旧 `GameSession` 及全仓测试保持 100% 绿灯 |

## 5. 涉及文件与测试

- 新增（`src/Mahjong.Session/`）：`IsomorphicGameSession.cs`、`IsomorphicGameSession.Flow.cs`、`IsomorphicGameSession.Seats.cs`、`IsomorphicSessionFactory.cs`。
- 新增测试（`src/Mahjong.Tests/Session/Isomorphic/`）：`IsomorphicProxyTestAdapter.cs`、`IsomorphicAuthorityRuleParityTests.cs`、`IsomorphicAuthorityTimeoutAndSeatsTests.cs`。
