# T-3a：同构权威流程实现与既有规则回归测试适配

状态：见任务表
依赖：[T-2](T-2-同构同步原语与驱动接缝.md)
对应 master：[M2.6](../M2.6-同构架构重构.md)
验收：L1（`dotnet build Mahjong.sln -warnaserror`、`dotnet test Mahjong.sln` 0 失败）；C1–C7 全过。

## 1. 目标

实现同构流程引擎 `IsomorphicGameSession` 的权威运行路径（Authority 模式），以 `ISyncChannel` + 每座独立 `IPlayerProxy` + `IPresentationSink` 驱动完整 8 局规则（含全部 M0.3 规则变体、超时托管与座位状态机），并通过薄适配器复用既有规则回归测试验证规则行为 100% 等价。

## 2. 过渡并行与测试复用策略

- **冻结旧 `GameSession` 保编译**：T-3a..T-6 期间既有 `GameSession` 保持只读冻结，新流程以 `IsomorphicGameSession` 并行落位，待 T-7 全部宿主切换完毕后删除旧类并定名为唯一 `GameSession`。
- **适配而非推倒重写既有回归测试**：仓库内既有 `RobbingKongFlowTests`、承包/连庄/跟庄/中马/七对/流局/超时等规则回归测试（数千行断言）核心验证的是局面与计分结果。本任务编写薄 `IPlayerProxy` 测试夹具适配器，把既有规则回归用例接入 `IsomorphicGameSession` 形成双跑回归，保全全部规则资产。

## 3. 权威模式 `RunGameLoop` 与流程契约

1. **首局起庄**：消费 `_rng.NextUInt() % 4` 决定庄家并 `PublishValue(SyncTag.Banker, bankerSeat)`。
2. **发牌与摸牌**：
   - 调用 `state.Deal(_rng, banker)`，为 `seat = 0..3` 的 13 张手牌分别 `PublishReveal(Hand, seat, slot, tile, Deal, privateViewerSeat: seat)`；
   - 正常摸牌与杠尾补牌后调用 `PublishReveal(Hand, seat, lastSlot, drawn, Draw, privateViewerSeat: seat)`；
   - **不下发未摸牌墙牌序**：牌墙仅在摸牌与中马翻牌时按正常流程揭示。
3. **单一回合决策点 `AskTurnAction(seat)`**：
   - 递增 `decisionId`，锚定 `startTick = Tick`、`deadlineTick = startTick + TurnTimeoutTicks`；
   - 调用 `proxies[seat].BeginDecision(...)` 轮询提交，或到 `deadlineTick` 后由权威确定性选出槽位升序第一张合法牌自动出牌；
   - 得出合法决策后发布 `ActionAnswer(decisionId, seat, verb, slot)`，并按动作在执行前发布对应公开 `CardReveal`：
     - `Discard`：先公开 `PublishReveal(Hand, seat, slot, tile, Discard)`，再 `state.Discard(seat, slot)`；
     - `Win`（自摸/七对）：先公开揭示赢家全部暗手牌，再按五步结算（胡牌/承包 → 跟庄 → 连庄 → 中马先 `PublishReveal` 马牌再算分 → `Release` 写回）；
     - `Kong`（暗杠/补杠）：补杠先公开揭示第 4 张牌并进入抢杠响应点（见第 4 节）；未抢杠或暗杠则公开揭示参与杠的手牌槽位，执行 `KongSkill.Commit` 记杠分并补牌揭示。
4. **恒开窗 + 服务端隐式自动 Pass（弃牌与抢杠响应点）**：
   - 每次弃牌（碰/明杠响应）或补杠预判（抢杠响应）后，流程**无条件**递增 `decisionId` 进入并发响应点，不发 `HasResponseWindow`；
   - **服务端隐式自动 Pass**：进入响应点同拍，权威端用 `CardAndSkillVerifier`（或抢杠胡判定）检查其余三座：
     - 对无合法动作的座位直接内部标记为 `Pass`，不等待其提交；
     - 若三座全部无合法动作（85%–90% 场景），当拍直接产出 `ActionAnswer(decisionId, NoSeat, Pass, 0)`（0 额外 tick 等待）；
     - 若存在合法候选座位，仅等待这些候选座位的 `IPlayerProxy` 提交或 `ResponseTimeoutTicks` 到期，按既定仲裁键（`杠 > 碰 → arrivalSeq → 座位升序`；抢杠按胡牌优先级）产出唯一 `ActionAnswer`；若胜者非 `Pass`，公开揭示胜者参与副露/抢杠的手牌后执行提交。
5. **座位状态机与托管**：保留 `Online` / `Grace` / `Bot` / `Offline` 四态、`ScanGraceDeadlines`（30s 宽限到期切 `BotPlayerProxy` 并发布 `SeatControl`）与 `ResumeSeat`（切回原代理并重置当前未决决策 deadline）。

## 4. 判据 C1–C7

| 编号 | 判据 |
|---|---|
| C1 | `IsomorphicGameSession`（Authority 模式）仅依赖 `ISyncChannel`、每座 `IPlayerProxy`、`IPresentationSink` 与 `Core`，不产生 `RequestOpened` / `RequestClosed` |
| C2 | 自己回合合并为单一 `AskTurnAction`，响应窗口恒开窗且无候选时当拍 0 延迟产出 `ActionAnswer(Pass)` |
| C3 | 牌面身份唯一由 `CardReveal` 承载，`ActionAnswer` 不带 `TileId`；牌墙不发未摸牌序 |
| C4 | 通过薄适配器接入既有核心规则回归测试（自摸、七对、明暗补杠、抢杠、杠上开花承包、12 张承包、跟庄、连庄、中马、流局、超时），100% 绿灯 |
| C5 | 4 Bot 确定性测试：同 seed 两遍运行得到完全相同的 `StateHash.Compute` 与逐条 `SyncRecord` 序列 |
| C6 | 座位 `Grace` → `Bot` 接管与 `ResumeSeat` 交还状态机单测全过 |
| C7 | 既有旧 `GameSession` 及全仓测试保持 100% 通过，主干持续可构建 |

## 5. 涉及文件与测试

- 新增（`src/Mahjong.Session/`）：`IsomorphicGameSession.cs`、`IsomorphicGameSession.Flow.cs`、`IsomorphicGameSession.Seats.cs`、`IsomorphicSessionFactory.cs`。
- 新增测试（`src/Mahjong.Tests/Session/Isomorphic/`）：`IsomorphicProxyTestAdapter.cs`、`IsomorphicAuthorityRuleParityTests.cs`、`IsomorphicAuthorityTimeoutAndSeatsTests.cs`。
