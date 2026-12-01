# T-3：同构 `GameSession` 核心流程与五端内存对拍验证

状态：见任务表
依赖：[T-2](T-2-同构同步原语与驱动接缝.md)
对应 master：[M2.6](../M2.6-同构架构重构.md)
验收：L1（`dotnet build Mahjong.sln -warnaserror`、`dotnet test Mahjong.sln` 0 失败）；C1–C9 全过。

## 1. 目标

实现严格同构的 8 局麻将流程引擎（过渡期命名为 `IsomorphicGameSession`，待 T-7 全端切换后定名为 `GameSession`），使权威端与任意客户端/观战镜像通过同一份协程状态机推进整场对局，并在纯内存中跑通「1 权威 + 4 座镜像 + 1 身份盲观战 + 1 全景镜像」全量规则对拍测试。

## 2. 运行模式与过渡并存策略

- **两种运行模式**：
  - `Authority`（单机或房主服务端）：持有 `IRandomSource`、`SyncStreamHub`、四座 `IPlayerProxy`（真人/远端/Bot）与超时代答/响应仲裁器；
  - `Mirror`（客机、观战或回放）：不持有 `IRandomSource`、不持有他家牌真相；持有 `MirrorSyncChannel`（消费同步流）与本视角 `IPlayerProxy`（本座真人或观战空代理）。
- **主干持续绿灯策略**：T-3..T-6 期间保留既有 `GameSession` 供未切换的 `LocalGame`/`TcpSessionHost`/`LanGame`/`ReplayPlayer` 编译通过；同构引擎先作为并行类落地并独立通过全套对拍测试。

## 3. 同构 `RunGameLoop` 流程契约

所有流程节点采用「同构走位 + 成对同步」原则，禁止权威与镜像在控制流上分叉：

1. **首局起庄**：权威消费 `_rng.NextUInt() % 4` 决定庄家并 `PublishValue(Banker, bankerSeat)`；镜像等待并消费 `Banker`。
2. **发牌**：权威调用 `state.Deal(_rng, banker)` 并为 `seat = 0..3` 的 13 张手牌分别 `PublishReveal(Hand, seat, slot, tile, Deal, privateViewerSeat: seat)`；镜像调用 `state.DealUnknown(banker)`，并消费属于自己可见视角的 13 条 `CardReveal` 原地 `RevealHandSlot`（他座与身份盲观战在此时无帧、手牌保持 13 张 `Tile.Unknown`）。
3. **摸牌**：权威 `state.DrawFromWall(seat)` 并 `PublishReveal(Hand, seat, lastSlot, drawn, Draw, privateViewerSeat: seat)`；镜像 `state.DrawFromWall(seat)`（得未知牌）并按可见性消费 `CardReveal`。
4. **单一回合决策点 `AskTurnAction(seat)`**：
   - 两端同步递增 `decisionId` 并计算 `deadlineTick = Tick + TurnTimeoutTicks`。
   - **决策阶段**：权威轮询当前座 `IPlayerProxy`（或等待 `TurnTimeoutTicks` 到期由权威确定性选第一张合法牌自动出牌），一旦得出合法动作即 `PublishAnswer(decisionId, seat, verb, slot, tileId)`；镜像端若是自己座位则通过 `LocalUiPlayerProxy` 本地用 `CardAndSkillVerifier` 算出可用动作（`Win` / `Kong` / `Discard`）并展示 UI，随后两端统一 `yield return WaitUntil(channel.TryConsumeAnswer(decisionId, out answer))`。
   - **执行阶段（消费同一 `answer` 后）**：
     - `Discard`：若 `answer.TileId` 对其他端不可见，权威先广播公开 `PublishReveal(Hand, seat, answer.Slot, tile, DiscardReveal)`；镜像先揭示该手牌槽位（若该座对本视角本已揭示则幂等校验一致），然后两端执行 `state.Discard(seat, answer.Slot)`。
     - `Win`（自摸/七对）：权威公开 `PublishReveal` 赢家全部暗手牌 → 两端先揭示赢家手牌再按 `ScoreManager` 执行胡牌、跟庄、连庄，再通过 `PublishReveal(Revealed, ...)` 揭示马牌，完成五步结算。
     - `Kong`（暗杠/补杠）：若为补杠，权威先对全员揭示第 4 张牌 → 两端进入**抢杠响应点**（见第 5 节）；若抢杠成胡则按抢杠结算本局；否则权威按 `KongPlan` 对全员揭示参与暗杠的 4 张手牌（或补杠 1 张），两端共同调用 `KongSkill.Commit` 记杠分并摸尾牌（随后对杠家/全景私密揭示新补牌）。
5. **弃牌响应点 & 抢杠响应点（消除隐藏信息分支）**：
   - 权威检查其余三家是否有人可碰/明杠（或抢杠胡），通过 `PublishValue(HasResponseWindow, hasAny ? 1 : 0)` 通知全端；镜像消费该开关，为 `0` 时**直接跳过**（绝大多数弃牌零额外等待与往返）。
   - 为 `1` 时两端同步递增 `decisionId` 并进入统一响应点：客户端 `LocalUiPlayerProxy` 本地自检本座是否可响应——**不能响应者自动静默提交 `Pass`**、可响应者亮出按钮；服务端收集三家（含托管 Bot）或到 `ResponseTimeoutTicks` 后按 `杠 > 碰 → arrivalSeq → 座位升序`（抢杠按胡牌优先级）裁决并 `PublishAnswer`；若胜者非 `Pass`，权威先公开揭示胜者手牌材料（碰 2 张 / 明杠 3 张），两端再同步执行 `Commit`。
6. **流局与终局**：牌墙为空时，权威依次公开揭示四家全部剩余暗手牌，两端回滚本局分数并调 `IPresentationSink.OnRoundEnded`；8 局结束后两端同步计算 `RoundRanking.Rank` 并调 `OnGameEnded`。

## 4. 座位托管与重连语义

- 保留 `Online` / `Grace` / `Bot` / `Offline` 四态机及 `ScanGraceDeadlines` / `TakeoverByBot` / `ResumeSeat`。
- 玩家断线宽限到期切 `Bot` 时，权威发布 `SeatControl(seat, Bot)` 并把该座的 `IPlayerProxy` 切换至 `BotPlayerProxy`；玩家 `ResumeSeat` 时切回 `RemotePlayerProxy` 并重置当前未决决策的 `deadlineTick`，发布 `SeatControl(seat, Online)` 与 `ActionAnswer` 重置提示。

## 5. 内存多端同构对拍验证（核心证据）

在 `Mahjong.Tests/Session/Isomorphic/` 编写确定性内存联调夹具，同时挂载 **1 个 Authority + 4 个座位 Mirror + 1 个身份盲观战 Mirror + 1 个全景 Mirror**，在无网络进程下跑完完整 8 局，并覆盖以下场景：
- 普通自摸、七对自摸、无鬼加倍；
- 碰、明杠、暗杠、补杠、抢杠胡；
- 杠上开花承包、12 张落地承包、跟庄、连庄、中马、流局；
- 超时自动出牌、断线 30s Bot 托管、宽限内断线重连（清空一个镜像重跑 `seq=1..N` + `UiDetached`/`UiAttached` 追平）。
- **每消费一个 `ActionAnswer` 断言一次**：每个镜像 `viewerSeat`（0–3、255）的 `StateHash.ComputePublicView(mirror.State, viewerSeat)` 与权威端 `StateHash.ComputePublicView(auth.State, viewerSeat)` **100% 一致**，且终局时全景镜像的 `StateHash.Compute` 与权威端完全一致。

## 6. 判据 C1–C9

| 编号 | 判据 |
|---|---|
| C1 | 同构流程引擎在 `Authority` 与 `Mirror` 模式下共用同一份 `RunGameLoop` 状态机代码 |
| C2 | 自己回合合并为单一 `AskTurnAction`，响应窗口前置 `HasResponseWindow` 且无合法动作客户端自动 `Pass` |
| C3 | 他家出牌/碰/杠/摊牌/翻马时镜像先就地 `RevealAt` 再提交规则，不出现未知牌误算 |
| C4 | 全部规则变体（连庄、跟庄、中马、抢杠、两类承包、七对）权威与四座/观战/全景镜像结果一致 |
| C5 | 五端内存对拍每决策点公开视图哈希 `ComputePublicView` 100% 匹配，终局全景哈希 `StateHash.Compute` 一致 |
| C6 | `SimpleBotPolicy` 在同构会话下 4 Bot 跑满 8 局，结果确定性可复现（同 seed 同命令得同终态哈希） |
| C7 | 断线 `Grace` → `Bot` 接管与 `ResumeSeat` 交还后，重新从 `seq=1` 追帧的镜像与持续在线镜像状态一致 |
| C8 | 倒计时锚点 `authorityTick + TimeoutTicks` 在重连重置后客户端计算准确 |
| C9 | 单帧 `Step` 纯内存无锁运行，4 Bot 8 局耗时满足既有性能基线 |

## 7. 涉及文件与测试

- 新增（`src/Mahjong.Session/`）：`IsomorphicGameSession.cs`、`IsomorphicGameSession.Flow.cs`、`IsomorphicGameSession.Seats.cs`、`IsomorphicSessionFactory.cs`。
- 新增测试（`src/Mahjong.Tests/Session/Isomorphic/`）：`InMemorySevenWayParityTests.cs`、`IsomorphicVariantsParityTests.cs`、`IsomorphicReconnectParityTests.cs`、`IsomorphicDeterminismTests.cs`。
