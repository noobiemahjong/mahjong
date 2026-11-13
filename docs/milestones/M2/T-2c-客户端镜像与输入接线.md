# T-2c 客户端网络镜像与输入接线（实施规格）

状态：见任务表
依赖：[T-2](T-2-传输与会话宿主.md)；复用 M0.2 [client §1](../../subsystems/client.md#1-启动与场景)/[§3](../../subsystems/client.md#3-视图投影) 与 M1 回放视图（[M1 T-1](../M1/T-1-SessionStream正式化.md#1-类型与接口)）
对应 master：[M2](../M2-局域网.md)
验收：里程碑口径 L2——手工验收链为主证据；同时 L1 门禁必须绿：`dotnet build Mahjong.sln -warnaserror --no-incremental` 0 警告、`dotnet test Mahjong.sln` 0 失败、doc-gate 0 errors。两机（或同机双进程）2 真人 + 2 Bot 完成 ≥1 局并可继续；C1–C12 全过。

## 1 本篇解决什么

T-2 §7 只交付占位大厅（`LanHost`/`NetworkLobby`），没有把 `Batch`/`Sync` 变成牌桌、也没有把点击变成 `Command` 上行；而 [T-3 §3](T-3-重连与托管.md#3-宽限与-bot-托管) 的 `detached`/`attached`、[T-4 §3](T-4-观战.md#3-可见性与流选择) 的观战投影、[T-5 §3](T-5-收口.md#3-手工验收链) 步 2 的对局链都以该能力为前提。M2 五篇规格无任务拥有它，T-5 手工链按现状不可执行；本篇补这一段。

协议零改动：不新增帧类型与 `CommandVerb`。两个既有事实先写清，避免再踩：

- `Deal`(0x03)/`HandSync`(0x04) 是本地专有种类，**没有顶层帧类型**（[T-1 §2](T-1-发现.md) 的「协议不写」指此），但它们**作为 Batch 子帧出现在座位流**：本座收到真实牌序列，他家降级为 2 字节 count（[T-4 §3](T-4-观战.md#3-可见性与流选择)）。客户端必须按子帧处理。
- `Batch` 子帧**没有长度前缀**：`[u8 eventType][payload]` 重复 `count` 次，长度由种类与自带计数字段决定（[protocol §3](../../specs/protocol.md#3-命令事件)）。拆分规则下沉为可复用公共读取器（§3 D1），不允许客户端自造长度表。

## 2 现有资产与复用锚点（开工前先读，全部已在仓内）

| 资产 | 位置 / 符号 | 本任务怎么用 | 约束 |
|---|---|---|---|
| 牌桌视图 | `res://Table.tscn`；`View/Table.cs`：`Render(TableViewState state, ClickRouter router, Action<HandTileView> onTile, Action<CommandVerb> onAction)` | 对局渲染唯一入口；四个回调直接接输入 | 既有节点名不改；只按 D6 增节点 |
| 视图状态 | `View/TableViewState.cs`：`TableViewState(RoundNo, ViewerSeat, WallCount, Players, Hand, SelectedTileId, EnabledActions, StatusLine)`；`PlayerView` 13 字段；`HandTileView(Id, Label, IsJoker, HandSlot)` | `LiveView.Build` 的返回类型 | 字段只增不改；**不加** deadline 字段 |
| 回放视图 | `View/ReplayView.cs`：`ApplyRange(IReadOnlyList<ReplayFrame>)`、`Build()`、`Reset()`、`SkippedFrameCount`；`Session/Replay/ReplayFrame.cs`：`(int FrameIndex, StreamEventKind Kind, ReadOnlyMemory<byte> Payload)` | 抽 `EventViewCore` 共用；回放公开面不变 | 抽取只搬实现；无 Client 自动测试（§9 如实写） |
| 逐事件规则源 | `Session/Replay/ReplayValidation.cs:362-450` 的私有 `IsSubFrameType`/`MeasureSubFramePayload`（0x03 与 0x10–0x1C 的长度表） | 抽成公共 `StreamSubFrameReader`，回放与实时共用 | 回放由此改调用，行为不变 |
| 本地投影 | `View/TableViewProjection.cs`（`internal static`）：`Project(GameSession, byte)`、`IsAllowed(AllowedVerbs, CommandVerb)`、`MapAllowedActions(AllowedVerbs)` | 只参考；LAN 用 `LiveView.Build` 与 `IsAllowed`（同程序集 internal 可用） | 不动 |
| 输入 | `Input/InputRouter.cs`（`InputRouter(GameSession, byte)`，唯一 `new` 在 `LocalGame.cs:328`）、`Input/ClickRouter.cs` | **不改**；单机路径零风险 | 不重构 |
| 大厅客户端 | `Client/Network/NetworkLobby.cs`：`JoinAsync`/`JoinCandidateAsync`、`Joined/Rejected/Failed/LobbyChanged/Closed`、`Connection`、`AttachRoomList`、`SendReady/SendStart`、`LanJoinOptions`、`JoinedMarkerPrefix`；`UI/NetworkLobby.cs` 在 `_ExitTree` 释放连接（:69-76） | 抽出 `LanConnection`；连接所有权移交 `LanMatch` | 标记与事件语义不变 |
| 房主宿主 | `Client/Network/LanHostMode.cs`：`Start(LanHostOptions)`、`Host`、`GamePort`、`ReadyMarkerPrefix`、`TryUpdateLobbySettings`；`UI/LanHost.cs` 的 `OnStartPressed` 现为空实现 | 房主自加入、开始对局、进对局 | 只增公开面（§3） |
| 房间列表 | `Client/Network/RoomList.cs`：`event JoinRequested(RoomCandidate, string)`、`OnConnectResult(bool, string?)` | 产品入口 | 不改行模型 |
| 加入路径 | `Session/Network/RoomJoinClient.cs`：`JoinAsync(RoomCandidate, RoomJoinRequest, ct)`；`RoomJoinClient(ITransport, TimeProvider, ReadOnlyMemory<byte>? contentHash = null)`；`EndpointTimeout` 2s / `TotalTimeout` 5s；`RoomCandidate` 为 16 参数 record + `RoomId`/`EndPoints`（`Discovery/RoomCandidate.cs:25-53`） | 客户端加入；房主自加入复用（需 `CreateLocal`，§3） | 不改握手 |
| 编解码 | `Core/Protocol`：`FrameCodec`（`WriteCommand/WriteAck/WritePing`、`TryParseCommand/TryParseAck/TryParsePing`、`MaxPayloadBytes`）、`BatchEncoder`（18B 批头）、`SyncEncoder`、`HandshakeCodec`；`Core/Flow/Commands.cs`：`GameCommand(Seq, ReceivedTick, Seat, Verb, Slot, CardId, RequestId)` | 写命令/Ack/Ping；批头对齐 | 不改布局 |
| 会话事件 | `SessionEventPayloadReader` 与 `SessionEventPayloads`：`RequestOpenedPayload(RequestId, Seat, Kind, Allowed, DeadlineTick)`、`DealPayload(Seat, Count, TileIds)`、`MeldPayload(...)`、`RevealPayload(Seat, Count, TileIds)`、`HandCountPayload(Seat, Count)` 等 | `EventViewCore` 读载荷 | 只读 |
| 鬼牌 | `ContentCatalog.Joker.Type`（`ReplayView.cs:659-660` 即此判据） | 客户端本地判 `IsJoker`；不依赖 Sync 1 | 不新增同步帧 |
| 心跳 | `Session/Network/HeartbeatMonitor.cs`（internal；5s Ping/15s 判死）；`Mahjong.Session.csproj:9-10` 已 IVT | 大厅与对局共用 | 不得再扩 IVT |
| 启动 | `Startup.cs`：`HostOptions/HostMode/JoinOptions`、`HasArgument/ParseOptionValue/OptionValue`、`LanHostScenePath`/`NetworkLobbyScenePath`；`Startup.tscn` 根是 `Node` + `Startup.cs`（:5） | 菜单、场景切换、连接移交 | 优先级 D-M2-54 不变 |
| 字体 | `UiFont.Apply(Control)`（`View/UiFont.cs:14`） | 新 Control 场景首行 | 不写死字体/颜色/`.ttf` |

## 3 对既有代码的只增改动（本任务实施，不改旧页本体）

| 位置 | 只增内容 | 理由 |
|---|---|---|
| `Session/Stream/StreamSubFrameReader.cs`（新，public） | `static bool TryRead(ReadOnlySpan<byte> data, int offset, out int consumed, out byte eventType, out ReadOnlySpan<byte> payload)`；长度表见 §5 | 子帧无长度前缀，必须单一来源；回放/实时共用 |
| `Session/Stream/BatchFrameReader.cs`（新，public） | `static bool TryDecode(ReadOnlySpan<byte> payload, out BatchFrame frame)`；`BatchFrame(long Tick, long SeqBase, IReadOnlyList<(byte EventType, ReadOnlyMemory<byte> Payload)> Frames)` | 批解码与服务端 `BatchEncoder` 对称；可单测 |
| `Session/Replay/ReplayValidation.cs` | 私有 `IsSubFrameType`/`MeasureSubFramePayload` 改为委托 `StreamSubFrameReader` | 消双份长度表；M1 回放用例作回归 |
| `Session/Network/Discovery/RoomCandidate.cs` | `public static RoomCandidate CreateLocal(IPEndPoint endPoint, string roomCode, ReadOnlyMemory<byte> contentHash, ushort protocolVersion, ushort rulesVersion, byte tickRate)`（`RoomId` 随机 16B、`EndPoints` 单端点、`Compatible=true`） | 房主自加入需要候选；RoomList 已有私有同类逻辑 |
| `Client/Network/LanHostMode.cs` | `Start(LanHostOptions options, bool deferAdvertising = false)`、`BeginAdvertising()`、`ContentHash` | 自加入先于广播，保证座位 0 |
| `Client/Network/NetworkLobby.cs` | 构造与 `JoinAsync` 增可选 `ReadOnlyMemory<byte>? contentHash`（透传 `RoomJoinClient`） | 房主路径复用宿主内容哈希，不二次加载 |
| `Client/View/Table.tscn`/`Table.cs` | 每个玩家块增 `HandCount`(Label)、`Revealed`(HBoxContainer)、`StateMark`(Label)；`Render` 写这三处 | 0x1B/0x1C 与座位状态必须有渲染落点（§4） |
| `Session` 的 `RequestOpened.Allowed` 计算 | 由窗口位掩码改为按 `CardAndSkillVerifier` 对**该请求座**收窄（payload 布局不变） | 客户端无 `GameState`，无法复刻杠校验；不收紧会亮非法杠并锁死窗口 |
| `Client/Network/LanMatch.cs`（新） | 进程内唯一对局载体：`LanConnection` + `SelfSeat` + `TickRate` + `ContentCatalog` + `Welcome` 五字段；`static LanMatch? Current`；`Dispose` 单口 | 场景切换无法传参；连接不能归场景所有 |
| `UI/LanLobby.tscn`/`LanLobby.cs`（新） | `Control` 根 + `RoomList` 实例；`_Ready` 创建 `NetworkLobby`、`AttachRoomList`，并承接 `JoinRequested` | 普通启动入口需要「列表 + 大厅」组合，`RoomList` 自身不持有连接 |

## 4 交付块 D1–D6

### D1 子帧与批解码（`Mahjong.Session/Stream`，公共、可单测）

- 长度表（字节）：`Deal`/`HandSync` = 2 + 2×count（首字节 seat、次字节 count）；`RoundStarted` 5；`TurnStarted` 9；`Drew` 7；`Discarded` 5；`Meld` 4 + 2×tiles；`RequestOpened` 20；`RequestClosed` 11 + answerLength（0 或 5）；`RoundEnded` 19；`GameEnded` 21 + rankCount；`SeatStateChanged` 2；`HorseRevealed` 3；`Reveal` 2 + 2×count；`HandCount` 2。
- 白名单：`0x03`、`0x04`、`0x10`–`0x1C`；其它类型视为协议错误（关闭连接，reason `protocol-error`）。
- `BatchFrameReader`：18B 头（tick/seqBase i64 LE、count u16 LE）+ 逐子帧；末尾必须恰好耗尽；批 payload 上限 `FrameCodec.MaxPayloadBytes − 18`（即 65517）；`count = 0` 合法（空批，仍计 seq）。
- 测试：`Session/Stream/StreamSubFrameReaderTests.cs`（7 例：逐种类固定长度、Deal/HandSync 变长、Reveal 变长、RequestClosed 0/5、截断、未知类型）；`Session/Stream/BatchFrameReaderTests.cs`（6 例：金标、count=0、count 与字节不符、尾随字节、18B 上限、`BatchEncoder` 往返）。
- 回放回归：`ReplayValidation` 委托后，M1 `Session/Replay/*` 既有用例必须全绿。

### D2 `LanConnection`（`Client/Network/LanConnection.cs`，新建）

- 职责：已握手连接的帧读循环、`Batch`/`Sync`/`Pong` 分发、Ack、5s Ping/15s 判死、关闭单口；握手另由 `RoomJoinClient` 完成（T-2），`LanConnection` 从已建立的 `IConnection` 构造。
- 公开面：`SelfSeat`、`TickRate`、`LastAppliedSeq`、`BatchReceived(long tick, long seqBase, IReadOnlyList<(byte, ReadOnlyMemory<byte>)>)`、`SyncReceived(byte kind, ReadOnlyMemory<byte> payload)`、`Closed`、`NextClientSeq()`、`SendCommandAsync(CommandVerb verb, int slot, ushort cardId, long requestId, CancellationToken)`、`SendLobbyCommandAsync(byte verb, CancellationToken)`、`SendAck(long ackSeq)`、`SendPingAsync`、`IAsyncDisposable`。
- 线程：读循环在后台 Task；事件只在该线程触发；订阅方只做一件事——把载荷投递到主线程（`Callable.From(action).CallDeferred()`），不在网络线程读 UI/视图。
- Ack 单一 owner：`LanConnection` 只提供 `SendAck(long ackSeq)`；`LiveView` 在主线程应用成功后回调发送 `seqBase + count − 1`。缺口批**不** Ack、直接置 `NeedsResync`；待应用队列上限 8 批，溢出时只保留最后一批并置 `NeedsResync`；Ping 5s、15s 无 Pong 关闭（reason `heartbeat-timeout`）。
- `LastAppliedSeq` 只由 `LiveView` 应用路径写；`LanConnection` 不带 seq 状态。
- 既有 `NetworkLobby` 的事件、`LAN JOINED seat=` 打印与三态行为不变（改为委托 `LanConnection`）。

### D3 `EventViewCore` + `LiveView`（`Client/View`，新建；`ReplayView` 改内部实现）

- `EventViewCore`：`ReplayView` 的逐事件应用核心（含 `0x03/0x04` 降级、`0x10`–`0x1C`、损坏跳过规则）抽为共享类；`ReplayView` 公开面与 `Build()` 行为不变。
- `LiveView`：`ApplyBatch(long tick, long seqBase, frames)`、`ApplySync(byte kind, payload)`（kind 4 忽略；0–3 记日志不消费，T-3 接管）、`ApplyHistory(IReadOnlyList<StreamFrame>)`（**本任务实现**：`Reset` 后按 seq 重放并清除 `NeedsResync`；T-3 重连调用它，不另实现）、`Build(byte viewerSeat)`（0–3 相对旋转；255 抛 `ArgumentOutOfRangeException`，观战分支归 T-4）、`NeedsResync`、`OpenRequest(RequestId/Allowed/DeadlineTick)`、`LastBatchTick`、`SelfHand`、`RoundResult`（`RoundEndedPayload` 的只读投影）、`GameResult`（`GameEndedPayload` 的只读投影）。
- 张数模型：`EventViewCore` 增 `_handCounts[4]`——`0x03/0x04` 写 count（本座取 `TileIds.Length`、他家取载荷 count）、`0x1C` 覆盖、`0x12` 该座 +1（本座 `tileId≥0` 才 +1）、`0x13/0x14` 按移除张数减；`Build` 的 `PlayerView.HandCount` 取该表而非手牌列表长度。
- seq：`LiveView` 应用 `LastAppliedSeq+1 .. seqBase+count−1`；`seq ≤ LastAppliedSeq` 丢弃；缺口置 `NeedsResync`、禁用输入、状态行「同步中」且不 Ack；`ApplyHistory` 补齐后清除。`ReceivedTick` 由服务端取会话 tick，客户端不填。
- 手牌：本座 `0x03/0x04` 真实序列 + `0x12 Drew`（`tileId≥0`）+ `0x13/0x14` 扣减；他家只用 `0x03/0x04` 的 count 与 `0x12` 的 `tileId=-1`，`0x1C` 若到达则以其为准（当前无生产方，见 §5 注）。

### D4 `LanGame`（`Client/Network/LanGame.cs`、`res://LanGame.tscn`，新建）

- 场景树：`Control` 根（脚本）→ `Table`（`res://Table.tscn` 实例，节点名必须是 `Table`）→ `ResultOverlay`（Control，复用 `LocalGame.tscn` 的 `Title/Body/ContinueButton/RestartButton/BackButton` 节点名与层级）。不加 `StatusLine` 节点；对局信息走 `TableViewState.StatusLine`。
- 每帧：若自上次渲染以来有新批/新 Sync 或计时文本变化 → `LiveView.Build(SelfSeat)` → `Table.Render(state, _clickRouter, onTile, onAction)`；倒计时文本由 `LastBatchTick`、`OpenRequest.DeadlineTick`、`TickRate` 写入 `StatusLine`。
- 输入：`onAction(verb)` 先 `TableViewProjection.IsAllowed(openRequest.Allowed, verb)` 过滤，再发命令；`onTile(handTile)` 仅在 `Discard` 允许时发。命令字段见 §6。发送后同请求禁点，`RequestClosed` 后复位。
- 结束：`RoundEnded`/`GameEnded` 用 `LiveView.RoundResult`/`GameResult` 填 `ResultOverlay`（`Title`/`Body`）；`BackButton` 回 `res://Network/RoomList.tscn`，`RestartButton` 置灰（重开归 T-3）。
- 拒绝：命令被服务端拒绝时以 `RequestClosed` 到达为准，按新请求的 `Allowed` 重算按钮，不锁死窗口。
- 只对 `SelfSeat 0–3` 生效；`255` 不进入本场景（C7）。

### D5 入口、房主自加入与生命周期（`Startup`、`UI/`、`LanMatch`）

- 菜单：`Startup.tscn` 改为 `Control` 根 + `Menu`(VBoxContainer) → `SingleButton`/`LanButton`/`QuitButton`（脚本仍挂 `Startup.cs`；`UiFont.Apply(this)` 在 `_Ready`，仅无网络/自动参数时建菜单并显示；`LanButton` → `res://Network/RoomList.tscn`，`SingleButton` → `res://LocalGame.tscn`，`QuitButton` → `Quit()`）。带 `--host/--join/--spectate/--autoplay/--smoke/--replay` 时跳过菜单，分支与优先级不变。
- 加入：`RoomList.JoinRequested`（由新增 `UI/LanLobby.tscn` 承载：`Control` 根 + `RoomList` 实例，脚本创建 `NetworkLobby` 并 `AttachRoomList`）→ `NetworkLobby.JoinCandidateAsync(..., contentHash)` → `Welcome` 后建 `LanMatch`（连接、座位、tickRate、`ContentCatalog` 一份）；`LobbyChanged` 见 `Playing` 且角色为玩家 → `ChangeSceneToFile("res://LanGame.tscn")`；`NetworkLobby._ExitTree` 仅当 `LanMatch.Current` 未持有该连接时才 Dispose。
- 观战：`--spectate` 只到大厅并保持连接；`Playing` 不切场景（画面归 T-4）；`Build(255)` 不在 T-2c 调用。
- 房主：`LanHostMode.Start(options, deferAdvertising: true)`（打印 `LAN HOST READY`）→ 立即用 `RoomCandidate.CreateLocal(127.0.0.1:GamePort, 房主 roomCode, ContentHash, ...)` + `RoomJoinClient` 自加入（`contentHash` 传宿主哈希，`Welcome` 5s 内到达且 `selfSeat==0`，否则一行 stderr + `Quit(1)`；保存 `playerToken` 供 T-3，不落盘）→ `BeginAdvertising()`。房主窗口停在 `UI/LanHost.tscn` 显示大厅人数/准备位；`StartButton`（Waiting 且 `Players≥1`）→ 经 `LanConnection.SendLobbyCommandAsync(6)` 开局；`LobbyChanged` 见 `Playing` → 同样切 `LanGame` 并由座位 0 继续对局。自加入先于广播，远端抢占座位 0 的窗口只剩手动 IP 的毫秒级竞态（C11 记残余风险）。
- 生命周期：`LanMatch.Current` 由创建者设置、由 `LanGame` 或退出路径 Dispose；同一进程只存在一个 `ContentCatalog`（`Startup.LoadContent()` 缓存，房主哈希与渲染共用）与一份 `TableCatalog`（仅服务端会话用，客户端不加载）。
- 房主进程的**客户端侧**与远端走完全相同的 `LanConnection → EventViewCore → LiveView → Build` 路径；客户端侧禁止读 `GameSession`/`GameState`、禁止调 `TableViewProjection.Project`，宿主侧只允许 `LanHostMode` 生命周期操作（C11 结构判据）。

### D6 牌桌最小扩展（`Table.tscn`/`Table.cs`）

- 每个玩家块增 `HandCount`(Label)、`Revealed`(HBoxContainer)、`StateMark`(Label)；节点名固定，父节点沿用现有块。
- `Render`：`PlayerView.HandCount` 写 `HandCount`（本座也显示张数）；`PlayerView.RevealedTiles` 用 `TileView` 画到 `Revealed`；`SeatState`/`IsOnline` 写 `StateMark`（在线空串、宽限「宽」、托管「托」、离线「离」）。
- 不改既有节点名、不换布局、不加牌面素材；`Table.tscn` 用 Godot MCP 或文本编辑完成并保存。

## 5 事件与批细则

| eventType | 应用 | 视图 |
|---|---|---|
| 0x03 Deal / 0x04 HandSync | 本座：`Seat/Count/TileIds` 覆盖手牌；他家：只取 `Count` 写张数 | 手牌/他家张数 |
| 0x10 RoundStarted | `RoundNo/BankerSeat/WallCount/DealerStreak` | 轮次、庄、余牌 |
| 0x11 TurnStarted | 当前座 + `DeadlineTick` | 高亮、倒计时 |
| 0x12 Drew | 本座 `tileId≥0` 入牌；他家 `tileId=-1` 不加牌 | 余牌 |
| 0x13 Discarded | 按 `tileId` 从本座手牌移除；写弃牌区（`Slot` 不用于显示顺序） | 弃牌 |
| 0x14 Meld | 副露加入；本座按 `TileIds` 移除手牌；非法整条跳过 | 副露 |
| 0x15 RequestOpened | 本座：记 `OpenRequest(RequestId, Allowed, DeadlineTick)`；他家：只影响按钮（不可点） | 按钮启用 |
| 0x16 RequestClosed | 关闭本座请求（`RequestId` 匹配） | 按钮复位 |
| 0x17 RoundEnded | 分数增量、动作类型 | 结算 |
| 0x18 GameEnded | 总分/名次 | 终局层 |
| 0x19 SeatStateChanged | `SeatState` 0–3 | `StateMark` |
| 0x1A HorseRevealed | 马座与牌 | 公共区 |
| 0x1B Reveal | 该座手牌序列写 `RevealedTiles` | `Revealed` |
| 0x1C HandCount | `Seat/Count` 写该座张数 | `HandCount` |
| Sync kind 4 | 大厅五字段 | 大厅层消费 |
| Sync kind 0–3 | 记录并忽略（T-3 恢复后消费） | 无 |

注：`0x1C` 当前无生产方（T-2 只落映射/编码，CR-M2T2-16 归 T-4/T-5）；T-2c 对玩家席位的张数只依赖 `0x03/0x04` 的 count 与 `0x12` 降级，收到 `0x1C` 则以其为准；这不影响 C3 的玩家路径。

## 6 命令上行（`Client/Network/LanCommandSender.cs`）

- `requestId` **来自服务端**：`RequestOpened.RequestId`；客户端不自造、不复用。非应答的大厅命令（verb 6/7）`requestId=0`、`clientSeq` 递增。
- `GameCommand` 的线上字段（`FrameCodec.WriteCommand`）：`clientSeq(u64)`、`seat(u8)`、`verb(u8)`、`slot(u16)`、`cardId(u16)`、`requestId(i64)`。
- 字段按动词：`Discard` → `slot = HandTileView.HandSlot`、`cardId = HandTileView.Id`；`Pong/Kong/Win/Pass` → `slot=0`、`cardId=0`（牌由服务端请求状态解析）；所有动词都必须匹配一个本座 open request。
- 门禁：`TableViewProjection.IsAllowed(AllowedVerbs, verb)` 通过且 `!NeedsResync` 才发；发出后同请求禁点直到 `RequestClosed`；无本地预测、无回滚、无重发。
- `clientSeq` 每连接从 1 单调、由 `LanConnection.NextClientSeq()` 分配。

## 7 判据 C1–C12

| 编号 | 判据（查什么/在哪查/命中算什么） |
|---|---|
| C1 | `StreamSubFrameReader`/`BatchFrameReader` 单测全绿；长度表与 §5 一致；未知类型返回 false；上限 = `MaxPayloadBytes − 18` |
| C2 | 无网络环境可查：`ReplayValidation` 委托后 M1 回放用例全绿；`LiveView` 的 Client 路径由 §9 的 Godot 回放探针 + 双进程对局手工链取证（无 Client 单测，如实记录） |
| C3 | 本座手牌只由本座 0x03/0x04/0x12/0x13/0x14 重建；他家张数来自 0x03/0x04 count 与 0x1C（若到）；0x1B 只写 `RevealedTiles`；`Table.tscn` 三节点存在且 `Render` 写值 |
| C4 | seq 连续应用、重复/回退丢弃、缺口置 `NeedsResync` 且不硬跳；`ApplyHistory` 补齐后清除并可继续；日志/状态行可查 |
| C5 | 命令 `requestId` 等于当前 `RequestOpened.RequestId`（抓包/日志可见）；verb 仅 1–5；未 allowed 点击无帧；同请求只发一次；按钮 = 服务端**已收窄**的 `Allowed`（只能碰时杠按钮不亮，探针） |
| C6 | 每批 Ack = `seqBase+count−1`；5s Ping；双进程挂机 >15s 无掉线；对局中无 `ack-out-of-range` |
| C7 | 无参启动见菜单；`RoomList`→大厅→对局；`--join` 同路径；`--spectate` 只到大厅（Playing 不切 `LanGame`） |
| C8 | 双进程/两机 2 真人 + 2 Bot 完成 ≥1 局（`RoundEnded` → 第 2 局 `RoundStarted`），四端手牌/弃牌/副露/分数一致；房主视角与远端同路径（房主客户端不读 `GameSession`） |
| C9 | `--smoke`/`--autoplay`/普通单机/回放播放四项冒烟不回归；全量单测 0 失败；`--replay` 金标文件照常 `REPLAY READY` |
| C10 | 不新增帧类型/verb；`Deal/HandSync` 仍无顶层帧；无观战渲染、无重连追帧、无 AOT |
| C11 | 房主：`LAN HOST READY` → 5s 内 `LAN JOINED seat=0` → 房主窗口 Waiting 可点开始；自加入失败/座位非 0 → 一行 stderr + 退出 1；残留竞态写明；结构判据：房主客户端路径 grep 不到 `Project(`/`GameSession` 直读 |
| C12 | 本页、master、T-5 依赖与步 1–2、`architecture`/`client` 页、预算、台账续号（结果「未跑」）、CR 表齐全 |

## 8 测试与门禁

| 证据 | 内容 | 数量 |
|---|---|---|
| `Session/Stream/StreamSubFrameReaderTests.cs` | 长度表逐项 | 7 例 |
| `Session/Stream/BatchFrameReaderTests.cs` | 批头/子帧/边界 | 6 例 |
| `Session/Replay/*`（既有，回填） | `ReplayValidation` 委托后全绿 | 既有全量 |
| `Session/Requests/AllowedNarrowingTests.cs` | C5：窗口只可碰时 `Allowed` 不含 `Kong`、可杠时含；服务端拒绝路径 | 5 例 |
| Godot 回放探针 | `--replay fixtures/replay/*.mjr`：`REPLAY READY` + 画面人工核对（Client 无自动测试） | 1 次 |
| 双进程手工链 | §9 | 1 次 |

门禁：`dotnet build Mahjong.sln -warnaserror --no-incremental`、`dotnet test Mahjong.sln`、`pwsh -File tools/doc-gate/doc-gate.ps1 -Fail`。

## 9 手工验收链

同机双进程即可（`127.0.0.1`）；两机时第二条换内网 IP。人数与座位与 T-5 §3 步 1–2 一致：**房主自加入占座位 0**。

| 步 | 操作 | 期望 |
|---|---|---|
| 1 | 机器 A `--host --room ABCDEF --discovery-port 47777 --game-port 5001` | 1 行 `LAN HOST READY port=5001` + 1 行 `LAN JOINED seat=0`；房主窗口大厅显示 1/4 |
| 2 | 机器 B 普通启动 → 局域网 → 列表 `Join`（或 `--join <ip> --game-port 5001`） | B 打印 `LAN JOINED seat=1`；两侧大厅人数 2/4、房主 0 |
| 3 | A 在房主窗口点「开始对局」 | 两窗口切入牌桌（其余 2 座 Bot）；`Sync kind 4` 转对局中 |
| 4 | 双方按提示出牌/响应 | 手牌、弃牌、副露、分数、按钮四端一致；他家张数可见 |
| 5 | 打至 `RoundEnded` 并进第 2 局 | 结算显示、`RoundStarted` 后继续；无断线、无 ack 越界 |

## 10 风险与已排除

- `ReplayView` 抽取**无 Client 自动测试**：回放探针（C9）与手工链是唯一证据；抽取只搬实现、公开面不变，若探针红则回退为「`LiveView` 内部组合 `ReplayView` 实例」而不双份规则。
- 房主自加入：广播延后到自加入成功后；手动 IP 毫秒级竞态可能让远端先占座位 0 → 自加入失败退出 1（不重试、不降级）。
- 线程：读循环后台，UI 更新一律 `Callable.From(...).CallDeferred()`；不跨线程读视图。
- 背压：客户端只消费；Ack 每批一次；不实现本地重放（T-3）。
- 不做：观战画面/全知（T-4）、追帧与 `detached/attached`（T-3）、AOT/两机九步链（T-5）、UI 成品化（M4）。

## 11 文档登记与 CR

实现批同批更新：`docs/architecture.md`（客户端镜像/输入出口）、`docs/subsystems/client.md`（局域网控制器与命令上行）、`docs/cookbook/lan.md`（T-5 建页并入手工链）、本页实施记录、[M2 master](../M2-局域网.md) T-2c 状态、`docs/reference/mutation-ledger.md` 续当前末号（结果「未跑」）、预算 json/baseline；AOT 入口归 T-5。

| CR | 内容 | 状态 |
|---|---|---|
| `CR-M2T2C-01` | T-5 页依赖列/§3 步 1–2/§6 A-1/§8 实施前置随本任务同步 | 已同步 |
| `CR-M2T2C-02` | `Deal/HandSync` 无顶层帧类型但作为 Batch 子帧出现；T-1 §2 措辞不展开，以本页 §1 为准 | 记录 |
| `CR-M2T2C-03` | `0x1C` 生产方仍归 T-4/T-5（CR-M2T2-16），本任务玩家路径不依赖它 | 记录 |
| `CR-M2T2C-04` | T-2 行为收紧：`RequestOpened.Allowed` 改为按请求座经 `CardAndSkillVerifier` 收窄（payload 不变）；T-2 页不重写，由实施批在 T-2 实施记录补一行 | 记录 |
| `CR-M2T2C-05` | `LiveView.ApplyHistory` 由本任务实现；T-3 重连只调用，不再另写追帧实现 | 记录 |

## 实施记录

未开工。
