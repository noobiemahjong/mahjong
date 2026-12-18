# 子系统：同构会话与同步层

> 本页只写类型、语义与契约；总体流程见 [architecture](../architecture.md)，设计决策见 [D25 Note](../../.agents/notes/implemented/architecture/2026-12-01-sgs-isomorphic-flow-refactor.md)。命名空间 `Mahjong.Session` 与 `Mahjong.Session.Sync`，依赖 `Mahjong.Core`，不引用 Godot/网络/时钟。

## 1. 核心类型

- `GameSession`：`sealed partial class`，全仓唯一会话类，同时支持权威（`IsAuthority = true`，持 `IRandomSource` 与 `AuthoritySyncChannel`）与镜像（`IsAuthority = false`，`IRandomSource == null`，持 `IMirrorSyncChannel`）。公开面包含 `State`、`Tick`、`IsStarted`、`IsGameOver`、`IsAuthority`、`ReplayId`、`ActiveDecision`、`StreamHub`、`RoundResults`、`Seats`、`Verifier`、`Start()`、`Step(long)`、`Submit(GameCommand)`、`GetSeatState(byte)`、`GetActiveProxy(byte)`、`SetSeatOffline(byte, int)`、`ResumeSeat(byte)`、`TakeoverByBot(byte)`、`BeginReconnect(byte)`、`CancelReconnect(byte)`、`MarkSeatTerminalOffline(byte)`。
- `LocalSessionFactory`：`static` 组装根，提供 `Create`、`CreateAuthority`、`CreateMirror`、`CreateSinglePlayer`、`CreateFourBots`，返回未启动的 `GameSession`；构造只向会话注入 `ContentCatalog`、`IWinChecker`、`IRandomSource?`、`ISyncChannel`、`IPlayerProxy[]` 与 `IPresentationSink?`，不读文件系统。
- `SessionConfig`：`HumanSeat`（0–3 或 null）、`BotCount`、`TickRate`、`TurnTimeoutTicks`、`ResponseTimeoutTicks`、`GraceTicks`（默认 300）、`HumanSeats`（null 时由 `HumanSeat` 推导）；合法性在 `GameSession` 构造统一校验。
- `SubmitResult`：`Accepted`、`Reason`（人类可读短句、非协议）、`RequestId`（接受时为被应答 `DecisionId`，拒绝为 0）。
- `DecisionContext` / `DecisionKind`：当前开放决策点的只读上下文（`DecisionId`、`Kind` 为 `TurnAction`/`DiscardResponse`/`RobbingKongResponse`、`StartTick`、`DeadlineTick`、`TargetSeat`、`TargetTile`、`AllowedBySeat`）。
- 命令与响应类型复用 `Mahjong.Core.Flow`（`GameCommand`、`CommandVerb`、`AllowedVerbs`、`RequestKind`、`ResponseWindow`）。

## 2. 四类同步原语与六流中枢（`Mahjong.Session.Sync`）

| 原语 | `SyncKind` | 载荷 | 语义 |
|---|---|---|---|
| `SyncValue` | 1 | `Tag`、`Value`、`AuthorityTick` | 权威标量（如首局庄家 `SyncTag.Banker`） |
| `CardReveal` | 2 | `Zone`、`Seat`、`Slot`、`TileId`、`Reason` | 指定区域槽位的牌面身份揭示（`TileZone.RevealAt`） |
| `ActionAnswer` | 3 | `DecisionId`、`Seat`、`Verb`、`Slot`、`AuthorityTick` | 决策点权威裁决（不含 `TileId`，补杠由 `Slot` 唯一指定） |
| `SeatControl` | 4 | `ControlKind`、`Seat`、`Value` | 座位托管状态（`SeatState`）或追帧静默开关（`UiAttachMode`） |

- `ISyncChannel`：成对同构通道接口（`TrySyncValue`/`TrySyncReveal`/`TrySyncAnswer`/`PublishSeatState`/`TryConsumeSeatControl`）。权威端 `AuthoritySyncChannel` 发布真值并写入 `SyncStreamHub`；镜像端 `IMirrorSyncChannel`（`MirrorSyncChannel` 与客户端 `NetworkSyncChannel`）从本视角流按序消费，无待消费记录时返回 false 令协程继续 `WaitUntil`。
- `SyncStreamHub`：持有 6 条相互独立且各自维护严格连续 `Seq`（1..N）的视角流——4 条座位流（`ForSeat(0..3)`）、身份盲观战流（`ForSpectator()`）与全景流（`ForPanorama()`）；发牌与摸牌的 `CardReveal` 仅落可见视角流（本座与全景），弃牌/副露/抢杠/摊牌/翻马等公开 `CardReveal`、`SyncValue`、`ActionAnswer`、`SeatControl` 六流广播；无跳号猜测。
- `ISyncRecorder`：全景录制接口，由 `AuthoritySyncChannel` 挂接于 255 流，回调 `Write(authorityTick, in SyncRecord)`、`OnRoundStarted`、`OnRoundEnded`、`Flush`、`Complete(finalPublicStateHash)`、`Fail(reason)`；录制异常在会话侧隔离，绝不中断对局。
- `MirrorCatchupRunner`：驱动镜像 `GameSession` 消费 `IMirrorSyncChannel` 积压记录直至耗尽或达到步数上限，供局域网重连、观战入场与回放快进复用。

## 3. 代理与表现层接缝

- `IPlayerProxy`：四座决策入口，内置 `LocalUiPlayerProxy`（本地玩家交互）、`BotPlayerProxy`（`SimpleBotPolicy` + `max(1, ceil(TickRate × 300 / 1000))` 拍延迟）、`RemotePlayerProxy`（局域网远端玩家上行命令桥接）与 `SpectatorNullProxy`（镜像他座与观战空代理）。
- `IPresentationSink`：表现层回调接口（发牌、摸牌、弃牌、副露、翻马、局结算、终局结算、座位状态变更、决策打开/关闭与追帧附着态）；默认 `NullPresentationSink` 无副作用，追帧期间由 `UiAttachMode(Detached/Attached)` 控制表现层静默。

## 4. 生命周期与座位状态机

- 构造：校验配置与依赖；合法组合在 `HumanSeats` 为 null 时为 `(null, 4)` 与 `(0–3, 3)`，显式给出 `HumanSeats` 时 `BotCount = 4 − HumanSeats.Count`；`TickRate`/`TurnTimeoutTicks`/`ResponseTimeoutTicks`/`GraceTicks` 均至少 1。镜像构造要求 `rng == null`。
- `Start()`：只允许一次，二次调用抛 `InvalidOperationException`；初始化四座状态（权威发布初始 `SeatState`），向 `ActionScheduler` 注册单根协程 `RunGameLoop`。
- `Step(tick)`：未启动抛 `InvalidOperationException`；`tick <= Tick` 抛 `ArgumentOutOfRangeException`；权威端先扫 `Grace` 到期座位切 `BotPlayerProxy`，再推进代理决策与 `ActionScheduler.Step(tick)`；镜像端消费待处理 `SeatControl` 与 `ISyncChannel` 记录推进同一协程，绝不本地触发超时。
- `Submit(command)`：校验座位、当前 `ActiveDecision`、动词位与 `CardAndSkillVerifier`，不抛异常；合法命令暂存于当前决策点，由 `Step` 结算并产出 `ActionAnswer`。
- 座位状态机：`Online (0)` → `SetSeatOffline` → `Grace (1)` → 宽限到期 `TakeoverByBot` → `Bot (2)`；`Grace`/`Bot` 经 `ResumeSeat` 立即交还并重置当前未决决策 deadline；`MarkSeatTerminalOffline` 或终局进入终态 `Offline (3)` 不可恢复；`BeginReconnect`/`CancelReconnect` 在重连追帧期间挂起宽限计时。

## 5. 同构 8 局流程

- 单根协程 `RunGameLoop` 跑满 8 局：首局由 `TrySyncValue(SyncTag.Banker)` 同步庄家，后续按赢家连庄/流局不变轮换；发牌后牌墙 84 张、四家各 13 张（镜像端他座手牌与整条牌墙以 `Tile.Unknown` 占位，可见槽位经 `TrySyncReveal` 就地 `RevealAt`），庄家摸第 14 张开始回合。
- 自己回合合并为单一 `TurnAction`（允许自摸/七对、合法暗杠/补杠与合法出牌）；出牌揭示弃牌槽位，暗杠/补杠先揭示材料牌再 `DeclareMeld` 并从墙尾补张；补杠槽位由 `ActionAnswer.Slot` 显式传递给 `KongSkill`，杜绝镜像歧义；补杠前恒开 `RobbingKongResponse` 窗口。
- 弃牌后恒开 `DiscardResponse` 窗口：权威端对无合法动作座位同拍内部置 `Pass`，无人可响应时零额外 RTT 直接产 `ActionAnswer(Pass)`；有合法动作座位等待提交或到期自动 Pass，按 `(杠 > 碰, arrivalTick 升序, 座位升序)` 仲裁；胜者碰后强制出牌，明杠后墙尾补张继续回合。
- 结算：自摸/抢杠按胡牌金额 → 跟庄 → 连庄 → 中马（墙头翻牌揭示入 `Revealed`）→ 公开摊牌揭示赢家手牌 → `Release` 写回 `PlayerState.Score`；流局四家公开摊牌、`RollbackRound` + `Release`（净 0）。8 局完成后标记全座 `Offline`、`IsGameOver = true`，录制器按 `StateHash.ComputePublicView(255)` 收尾。
