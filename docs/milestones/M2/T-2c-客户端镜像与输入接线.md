# T-2c 客户端网络镜像与输入接线（实施规格）

状态：见任务表
依赖：[T-2](T-2-传输与会话宿主.md)；复用 M0.2 [client §1](../../subsystems/client.md#1-启动与场景)/[§3](../../subsystems/client.md#3-视图投影) 与 M1 回放视图（[M1 T-1](../M1/T-1-SessionStream正式化.md#1-类型与接口)）
对应 master：[M2](../M2-局域网.md)
验证：L1（`dotnet build Mahjong.sln -warnaserror --no-incremental` 0 警告、`dotnet test Mahjong.sln` 0 失败）+ L2（doc-gate 0 errors）+ §9 手工链（两台机器或同机双进程，2 真人 + 2 Bot 完成 ≥1 局并可继续）；C1–C12 全过。

## 1 本篇解决什么

T-2 §7 只交付占位大厅，没有把 `Batch`/`Sync` 变成牌桌、也没有把点击变成 `Command` 上行；[T-3 §3](T-3-重连与托管.md#3-宽限与-bot-托管)、[T-4 §3](T-4-观战.md#3-可见性与流选择)、[T-5 §3](T-5-收口.md#3-手工验收链) 步 2 都以该能力为前提。M2 无任务拥有它，T-5 手工链按现状不可执行；本篇补这一段。

协议不新增帧类型与 `CommandVerb`。两个既有事实先写清：

- `Deal`(0x03)/`HandSync`(0x04) 无顶层帧类型，但**作为 Batch 子帧出现在座位流**：本座真实牌序列、他家 2 字节 count（[T-4 §3](T-4-观战.md#3-可见性与流选择)）。客户端按子帧处理；回放侧继续拒收 `0x04`（既有契约），因此子帧读取器按**用途档**过滤（§4 D1）。
- `Batch` 子帧**无长度前缀**：`[u8 type][payload]` 重复 `count` 次，长度由种类与自带计数字段决定（[protocol §3](../../specs/protocol.md#3-命令事件)）。长度表下沉为 Session 公共读取器（§3），客户端不自造。
- protocol §3 的两句「`Deal/HandSync` 不占 eventType」「`0x1C` 是唯一来源」与实现不符：本任务实施批同批修订为「不占顶层帧类型、可作 Batch 子帧」「0x03/0x04 的 count 起算，0x1C 到则以它为准」（CR-02/CR-06）。
- 入口以 UI 为准（§4 D5、§7 C7）；`--host/--join/--spectate` 只作开发与自动化快捷方式，不参与 §9 验收。

## 2 现有资产与复用锚点（开工前先读）

| 资产 | 位置 / 符号 | 用法与约束 |
|---|---|---|
| 牌桌 | `res://Table.tscn`；`View/Table.cs:96` `Render(TableViewState, ClickRouter, Action<HandTileView>, Action<CommandVerb>)` | 唯一渲染入口；既有节点名不改，只按 D6 增节点与刷新比较 |
| 视图状态 | `View/TableViewState.cs:15-42`：`TableViewState(RoundNo, ViewerSeat, WallCount, Players, Hand, SelectedTileId, EnabledActions, StatusLine)`、`PlayerView` 13 字段、`HandTileView(Id, Label, IsJoker, HandSlot)` | `LiveView.Build` 返回类型；不加字段 |
| 回放视图 | `View/ReplayView.cs`：`ApplyRange/SetStatusLine/Build/Reset/SkippedFrameCount`；`Session/Replay/ReplayFrame.cs:9` | 只共享事件应用内核；公开面与行为不变 |
| 回放长度表 | `Session/Replay/ReplayValidation.cs:362-450` 私有 `IsSubFrameType`/`MeasureSubFramePayload` | 抽为公共读取器；回放档过滤 `0x04`，行为不变 |
| 投影参考 | `View/TableViewProjection.cs`（internal static）：`Project(GameSession, ContentCatalog, byte, ushort?, string, IReadOnlyList<CommandVerb>)`、`IsAllowed(AllowedVerbs, CommandVerb)`、`MapAllowedActions` | LAN 只用 `IsAllowed`/`MapAllowedActions`；不调 `Project` |
| 大厅逻辑 | `Client/Network/NetworkLobby.cs`：`JoinAsync/JoinCandidateAsync`、`Joined/Rejected/Failed/LobbyChanged/Closed`、`Connection`、`AttachRoomList`、`SendReady/SendStart`；`JoinCandidateAsync` 打印 `LAN JOINED seat=`、`HandleSync` 发 `LobbyChanged`、`DisposeAsync` 取消并释放连接 | 抽 `LanConnection` 后由它独占读循环/Ack/Ping；新增 `Detach()` 移交；`_ExitTree` 按是否移交决定 |
| 大厅 UI | `UI/NetworkLobby.cs`：`_Ready` 只按 `Startup.JoinOptions` 直连；`OnLobbyChanged` 写文本、观战禁按钮；`_ExitTree` 调 `DisposeAsync` | 增 Browse 模式（RoomList 子实例）、LanMatch 与 Playing 切场景、Detach 规则 |
| 房主 UI | `UI/LanHost.cs`：现只有状态文本与占位 `OnStartPressed`；`UI/LanHost.tscn` 8 节点（Title/RoomLine/StatusLine/HintLine/StartButton/OmniscientToggle/QuitButton） | 改成房主真实入口：自加入、大厅信息、Start、Playing 切场景 |
| 房主宿主 | `Client/Network/LanHostMode.cs`：`Start(LanHostOptions)` 内自 `ContentCatalog.Load`（:138-140）；`Host` 只暴露 `Port/NextConnectionId/Spectators`；`ReadyMarkerPrefix`、`TryUpdateLobbySettings` | 增 `Start(options, ContentCatalog, bool deferAdvertising = false)`、`BeginAdvertising()`、`Content` |
| 列表 | `Client/Network/RoomList.cs`：`event JoinRequested(RoomCandidate, string)`、`OnConnectResult`；`_Ready` 自建发现客户端；`RoomRow.tscn` 行内含 `Join` 按钮 | 由 `UI/NetworkLobby` 以子实例承载；增「创建房间」「观战」入口 |
| 加入/自加入 | `Session/Network/RoomJoinClient.cs`：`JoinAsync(RoomCandidate, RoomJoinRequest, ct)`、`EndpointTimeout` 2s、`TotalTimeout` 5s、ctor 可传 `contentHash`；`RoomCandidate` 16 参数 record + `RoomId`/`EndPoints` | 客户端加入走它；自加入构造本地候选（`CreateLocal`，§3） |
| 编解码 | `Core/Protocol/FrameCodec.cs`：`WriteCommand` payload **21B** = `requestId i64`+`clientSeq i64`+`verb u8`+`slot u16`+`cardId u16`（无 seat，`CommandIngress.cs:164-171` 由连接绑定座位）；`WriteAck/WritePing/TryParse*`、`MaxPayloadBytes`；`BatchEncoder` 18B 批头；`Core/Flow/Commands.cs:57-64` `GameCommand(Seq, ReceivedTick, Seat, Verb, Slot, CardId, RequestId)` 是内存结构 | 写命令/Ack/Ping；区分「线上 21B」与「内存 7 字段」 |
| 事件载荷 | `SessionEventPayloadReader`/`SessionEventPayloads`：`RequestOpenedPayload(RequestId, Seat, Kind, Allowed, DeadlineTick)`、`DealPayload(Seat, Count, TileIds)`、`MeldPayload(Seat, Kind, TileIds, TargetSeat)`、`RevealPayload(Seat, Count, TileIds)`、`HandCountPayload(Seat, Count)`、`RoundEndedPayload`、`GameEndedPayload` | `EventViewCore` 只读 |
| 鬼牌 | `ContentCatalog.Joker.Type`（`ReplayView.cs:659-660` 的判据） | 本地算 `IsJoker`；不依赖 Sync 1 |
| 心跳 | `Session/Network/HeartbeatMonitor.cs`（internal；5s/15s）；`Mahjong.Session.csproj:9-10` IVT | 大厅与对局共用；不再扩 IVT |
| 内容目录 | `ContentCatalog.Load(ContentPaths.Resolve())` 现由各宿主就地加载 | 进程级 `Startup.Content` 单例（§3） |
| 启动 | `Startup.cs:27` 根节点 `Node`；`HostOptions/HostMode/JoinOptions`；`Startup.tscn:5` | 改 `Control` 菜单 + 模式静态字段；优先级 D-M2-54 不变 |
| 字体 | `UiFont.Apply(Control)` | 新 Control 场景首行 |

## 3 对既有代码的改动清单（本任务实施；表标题含必须修改的旧文件）

| 位置 | 改动 |
|---|---|
| `Session/Stream/StreamSubFrameReader.cs`（新，public） | `enum SubFrameProfile { Replay, Live }`、`enum SubFrameError { None, Unsupported, Truncated, BadAnswerLength }`；`IsSupported(byte type, SubFrameProfile profile)`；`TryRead(ReadOnlyMemory<byte> data, int offset, int available, SubFrameProfile profile, VisibilityPolicy policy, out int consumed, out byte eventType, out ReadOnlyMemory<byte> payload, out SubFrameError error, out int requiredBytes)`（`available` 限定窗口；payload 为原内存切片，不复制；`requiredBytes` 仅供调用方拼错误文案；手牌类长度由 `policy` 定长，CR-M2T2C-10）；长度表见 §4 D1；`Replay` 档拒收 `0x04`，`Live` 档接受 `0x03/0x04/0x10–0x1C` |
| `Session/Stream/BatchFrameReader.cs`（新，public） | `TryDecode(ReadOnlyMemory<byte> payload, SubFrameProfile profile, VisibilityPolicy policy, out BatchFrame frame)`（唯一入口，策略透传；三参全景默认重载已删，CR-M2T2C-12）；`BatchFrame(long Tick, long SeqBase, IReadOnlyList<(byte EventType, ReadOnlyMemory<byte> Payload)> Frames)`；尾随字节/子帧数与 `count` 不符即 false |
| `Session/Replay/ReplayValidation.cs` | 只把「类型过滤 + 长度计算 + `answerLength∈{0,5}` 校验」委托 `StreamSubFrameReader`（`Replay` 档）；**段名与错误文案/`expected`/`actual` 的构造留在本类**（`RequireSubFrameBytes` 用 `requiredBytes` 与既有段名，`ReplayCorruptionTests` 的 `Assert.Equal("expected=21 字节（GameEnded 头）")` 不变）；`Unsupported`→`FrameType`（文案含 `0x04`）、`Truncated`→`BatchMismatch`、`BadAnswerLength`→`BatchMismatch`（answerLength 文案）。 |
| `GameSession.cs:358` 的 `EmitRequestOpened` 调用点（`SessionEventBuffer` 只做缓冲；`GameSession.Flow.cs:55-89` 是自摸/出牌，不是响应窗口） | **只改发出去的 payload 的 `Allowed`**：用 `SessionRequestRegistry.TryGetResponseTarget(requestId)`（:355-364）取目标弃牌，按 `CardAndSkillVerifier` 对该请求座收窄（唯一变化是响应窗口的 `Kong` 位）；`PendingRequest.Allowed` 与 `SubmitCore` 的拒绝判据不变（CR-04/CR-06） |
| `Session/Network/Discovery/RoomCandidate.cs` | `public static RoomCandidate CreateLocal(IPEndPoint, string roomCode, ReadOnlyMemory<byte> contentHash, ushort protocolVersion, ushort rulesVersion, byte tickRate)`；`RoomId` 随机 16B、`EndPoints` 单端点、`Compatible=true` |
| `Client/Network/LanConnection.cs`（新） | 已握手连接的**唯一**读循环：`Batch/Sync/Pong` 分发、`SendCommandAsync(requestId, clientSeq, verb, slot, cardId)`、`SendLobbyCommandAsync(byte verb)`、`SendAck(long ackSeq)`、`SendPingAsync`、5s/15s、`Closed`；由 `NetworkLobby` 在握手成功后构造并独占 |
| `Client/Network/NetworkLobby.cs` | 公开 `SelfSeat`（来自 `Welcome`）；构造增可选 `ContentCatalog`/`contentHash`；握手成功后建 `LanConnection` 并由它读；`Detach() → LanConnection`（停本对象订阅与心跳，**不关连接**）；`DisposeAsync` 仅在未 Detach 时释放；`JoinCandidateAsync` 仍打印 `LAN JOINED seat=` |
| `Client/Network/LanMatch.cs`（新） | `LanConnection + SelfSeat + TickRate + ContentCatalog + Welcome` 五字段；`static LanMatch? Current`；`Take(NetworkLobby)` 调 `Detach`；`Dispose` 单口 |
| `Client/View/EventViewCore.cs`/`LiveView.cs`（新） | `EventViewCore`：事件应用内核（`ReplayView` 共用，`Build` 不共享）；`LiveView`：`ApplyBatch/ApplySync/ApplyHistory/Build(0–3)/NeedsResync/OpenRequest/LastBatchTick/SelfHand/RoundResult/GameResult`，`Build(255)` 抛 `ArgumentOutOfRangeException` |
| `Client/Network/LanGame.cs` + `res://LanGame.tscn`（新） | `Control` 根 → `Table`（`Table.tscn` 实例，节点名恰为 `Table`）→ `ResultOverlay`（复用 `LocalGame.tscn` 的 `Title/Body/ContinueButton/RestartButton/BackButton` 节点名与层级）；`BackButton` 回主菜单 `res://Startup.tscn` |
| `Client/View/Table.tscn`/`Table.cs` | 每玩家块增 `HandCount`(Label)/`Revealed`(HBoxContainer)/`StateMark`(Label)；`Render` 写三处；`SamePlayer` 增 `SameTiles(RevealedTiles)` 与 `SeatState/IsOnline` 比较 |
| `Client/Startup.tscn`/`Startup.cs` | 根 `Node`→`Control`；主界面 `Menu`(VBox) → `SingleButton`/`LanButton`/`QuitButton`（单机游玩/局域网游玩/退出）；`static LanUiMode`（None/Browse/Join/Spectate）；`static ContentCatalog Content`（懒加载单例）；`--host/--join/--spectate` 只作为开发快捷方式（设模式后直接进对应场景），产品路径不从参数起步 |
| `Client/UI/NetworkLobby.tscn`/`.cs` | 场景加 `RoomList` 子实例（只经 `NetworkLobby.AttachRoomList` 订阅 `JoinRequested`，不再自订阅）；`.cs` 增 Browse/Join/Spectate 三态（**先判模式再判 `JoinOptions`**：Browse 无 `JoinOptions` 不得早退）；Browse 显示「创建房间」按钮与创建面板；创建成功切 `UI/LanHost.tscn`；`LobbyChanged(Playing) && SelfSeat!=255` → `LanMatch.Take` + 切 `LanGame`；`_ExitTree` 未移交则 Dispose；Host 不在此场景 |
| `Client/UI/RoomList` 承载（`UI/NetworkLobby` 的 Browse 面板） | `CreateRoomButton` + `CreatePanel`（`RoomName`/`RoomCode`/`GamePort`/`CreateButton`/`CancelButton`/`ErrorLine`）；`RoomList` 行加「观战」按钮并发 `JoinSpectateRequested`；创建房间把 `LanHostOptions` 交给 `UI/LanHost`（同进程起宿主，不重启、不带参数）；端口冲突在 `ErrorLine` 显示并留在列表（**不** `Quit(1)`） |
| `Client/UI/LanHost.cs`/`.tscn` | 房主真实入口：`_Ready` 建 `NetworkLobby`（role 0）自加入、订阅 `Joined/LobbyChanged/Closed` 写 `StatusLine`（人数/准备位）；`StartButton`→`SendStart`；`OmniscientToggle` 不变；`Playing` → `LanMatch.Take` + 切 `LanGame`；自加入失败 `GD.PrintErr` + `Quit(1)` |
| `Client/UI/LanLobby`? | 不建；列表由 `UI/NetworkLobby.tscn` 的 `RoomList` 子实例承载，避免第二套大厅 |

## 4 交付块 D1–D6

### D1 子帧与批解码（`Mahjong.Session/Stream`，公共、可单测）

长度表（字节）：`Deal/HandSync` 两形态——本座全量 2 + 2×count（`payload[0]`=seat、`payload[1]`=count），他座与观战降级 2（只 seat 与 count、无牌面），接收方按本流可见性策略 `policy.CanSeeTileOf(payload[0])` 定长（CR-M2T2C-10，线上字节不变）；`RoundStarted` 5；`TurnStarted` 9；`Drew` 7；`Discarded` 5；`Meld` 4 + 2×count（`payload[2]`=count）；`RequestOpened` 20；`RequestClosed` 11 + answerLength（`payload[9..11]`，0 或 5）；`RoundEnded` 19；`GameEnded` 21 + `payload[20]`（replayId 字节数）；`SeatStateChanged` 2；`HorseRevealed` 3；`Reveal` 2 + 2×count（`payload[1]`）；`HandCount` 2。

- `Replay` 档：`0x03` 与 `0x10`–`0x1C`（`0x04` 拒收，回放契约不变）；`Live` 档：`0x03/0x04/0x10`–`0x1C`。未知类型两档都拒。策略只影响两形态长度：`Reveal`(0x1B) 恒 2 + 2×count、`0x1C` 恒 2，其余长度与策略无关。
- 批头 18B（tick i64、seqBase i64、count u16，LE）；payload 上限 `FrameCodec.MaxPayloadBytes − 18 = 65517`；`count=0` 合法（仍计 seq）。
- 测试：`Session/Stream/StreamSubFrameReaderTests.cs`（11 例：固定长度、Deal/HandSync/Reveal 变长、RequestClosed 0/5、GameEnded 变长、截断、未知类型、两档过滤、降级两形态、三档策略矩阵、Reveal/HandCount 不读策略）；`Session/Stream/BatchFrameReaderTests.cs`（10 例：金标、count=0、count/字节不符、尾随、上限、`BatchEncoder` 往返、混合批、降级后不错位、观战全降级、全景全量）。
- 回放回归：`ReplayValidation` 委托后 M1 `Session/Replay/*` 全绿（含 `ReplayBatchTests` 拒收 0x04 用例）。

### D2 `LanConnection`（`Client/Network/LanConnection.cs`）

- 从 `NetworkLobby` 抽出：已握手连接的**唯一**读循环与写出；公开 `SelfSeat/TickRate/Closed/NextClientSeq()/SendCommandAsync(long requestId, long clientSeq, CommandVerb verb, ushort slot, ushort cardId, CancellationToken)/SendLobbyCommandAsync(byte verb, CancellationToken)/SendAck(long ackSeq)/SendPingAsync`。
- **不持有 seq 状态**；`LastAppliedSeq` 只在 `LiveView`。Ack 由 `LiveView` 应用成功后经回调发出（规则见 §4 D3）；待应用队列上限 8 批，溢出保留最后一批并置 `NeedsResync`。
- 失步出口（本任务不依赖 T-3 也能收敛）：`NeedsResync` 置位或队列溢出后，关闭连接并让 `Closed` 带 `reason=desync`，UI 回大厅并提示「同步失败」；T-3 的重连追帧接入后才由 `ApplyHistory` 恢复。
- 线程：读循环在后台 Task；事件只在该线程触发；订阅方只做 `Callable.From(action).CallDeferred()`，不在网络线程读 UI/视图。
- 交接：`NetworkLobby.Detach()` 返回同一 `LanConnection`，此后大厅不再订阅/心跳/Ack；`NetworkLobby.DisposeAsync` 仅在未 Detach 时释放连接。
- 线程与所有权：读循环把每批解码成**自有副本**（不复用读缓冲）放入线程安全队列；`LanGame._Process` 在主线程 `TryDequeue` 排空并应用（不用 `CallDeferred` 传帧）；`LobbyChanged/Closed` 才走 `Callable.From(...).CallDeferred()`。
- 交接期不丢帧：`LanConnection` 持 16 批 ring（交接用）与 8 批实时队列（主线程消费）；溢出时合并为「最后一批 + 置 `NeedsResync`」并走上面的失步出口；`LanGame._Ready` 先 drain 再订阅。
- 坏帧：`Unsupported/Truncated/BadAnswerLength` 一律关闭连接，`Closed` 事件带 `reason=protocol-error`，由 UI 写状态行（不写 stderr，避免撞 T-5 §1 的 stderr 白名单）。
- Ack：只在 `LiveView` 应用成功后发；`count=0` 的批与整批已应用的重复批不发；前向跳号照常发（CR-M2T2C-20）。

### D3 `EventViewCore` + `LiveView`（`Client/View`）

- `EventViewCore`：`ReplayView` 的逐事件应用内核（含 0x03/0x04 降级、0x10–0x1C、损坏跳过）；**`ReplayView.Build()` 继续用 `_hands[seat].Count`、`RevealedTiles` 恒空**（回放行为不变），`LiveView.Build` 才用张数表与揭示。
- `LiveView(ContentCatalog content, Action<long> sendAck)`（CR-M2T2C-17）：`ApplyBatch(tick, seqBase, frames)`、`ApplySync(byte kind, payload)`（kind 4 忽略，0–3 记日志不消费）、`ApplyHistory(IReadOnlyList<StreamFrame>)`（Reset 后重放、清除 `NeedsResync`；T-3 重连调用它，不另实现）、`Build(byte viewerSeat)`（0–3 旋转；255 抛 `ArgumentOutOfRangeException`，分支归 T-4）、`NeedsResync`、`OpenRequest(RequestId/Allowed/DeadlineTick)`、`LastBatchTick`、`SelfHand`、`RoundResult`、`GameResult`。
- 张数模型：`_handCounts[4]`；`0x03/0x04` 写 count（本座 `TileIds.Length`、他家载荷 count）；`0x1C` 覆盖；`0x12` 该座 +1；`0x13` −1；`0x14` 按 `MeldKind`：Pong −2、KongExposed −3、KongConcealed −4、KongSupplement −1；`0x1B` 只写 `RevealedTiles` 不改张数；非法载荷跳过。
- seq：整批已应用（`seqBase + count − 1 ≤ LastAppliedSeq`）丢弃且不 Ack；前向跳号（`seqBase > LastAppliedSeq + 1`，含首批 `seqBase > 1`）是可见性过滤整帧跳过的结果，整批应用、`LastAppliedSeq` 前进到 `seqBase + count − 1`、照常 Ack、不置 `NeedsResync`（CR-M2T2C-20）；`NeedsResync` 只由 seq 回绕等真实故障置位，置位后禁用输入、状态行「同步中」（不永久停住）；`ApplyHistory` 补齐后清除。`SkippedSeqGapCount`/`SkippedSeqFrameCount` 供取证，不进界面。

### D4 `LanGame`

- 每帧顺序照 `LocalGame.cs:130-134`：`Build(SelfSeat)` 仅在有新批/新 Sync 时重建并缓存 → `_clickRouter.BeginFrame()` → `_table.Render(缓存 state, _clickRouter, OnTile, OnAction)` → `RegisterOverlayButtons()`（overlay 可见时登记 `Continue/Back`，与 `LocalGame.cs:206-219` 同款；`RestartButton` 节点保留但不登记、场景内隐藏——LAN 无重开语义，CR-M2T2C-19）→ `DrainPointers()`（从 `MousePointerSource`/`TouchPointerSource` 两个源排空后 `_clickRouter.Feed`，与 `LocalGame.cs:193-204` 同款）→ 更新倒计时文本。`_UnhandledInput` 只做两个源的 `Push(event)`（与 `LocalGame.cs:103-111` 同款；`IPointerSource` 只有 `Push/TryRead`）。`ResultOverlay` 三个按钮在 `LocalGame.tscn` 里 `mouse_filter=2`、只经 `ClickRouter.Register` 生效，不连 `Pressed`。
- 倒计时写入 `Build` 的 `StatusLine`，由 `Table` 的 `Info` 标签渲染（`Table.cs:130`），不新增节点。
- `RoundResult/GameResult` 填 `ResultOverlay`；`BackButton` 回主菜单 `res://Startup.tscn`（不设 Browse，避免房主加入自己的房）。
- 输入：`onAction(verb)` 先 `TableViewProjection.IsAllowed(OpenRequest.Allowed, verb)`，通过后 `SendCommandAsync(OpenRequest.RequestId, NextClientSeq(), verb, slot, cardId)`；`onTile` 只在 `Discard` 允许时发（`slot=HandSlot`、`cardId=Id`）；`Pong/Kong/Win/Pass` 的 `slot/cardId=0`；发出后同请求禁点至 `RequestClosed`；服务端拒绝时以 `RequestClosed` 到达为准复位，不锁死。
- 仅 `SelfSeat 0–3` 进入本场景；255 只留大厅。

### D5 入口、房主自加入与生命周期

- 主界面：`Startup.tscn` `Control` 根 + `Menu`(VBox) → `SingleButton`/`LanButton`/`QuitButton`（单机游玩 / 局域网游玩 / 退出）；`SingleButton` → `res://LocalGame.tscn`；`LanButton` → `LanUiMode.Browse` + `res://UI/NetworkLobby.tscn`；`QuitButton` → `Quit()`。
- 房间列表（Browse）：`UI/NetworkLobby` 内的 `RoomList` 子实例自动刷新（UDP 47777），每行「加入」「观战」；底部「创建房间」按钮打开创建面板；手动 IP/端口沿用 `RoomList` 既有输入。
- 创建房间：面板字段 `RoomName`（默认「玩家 的房间」）、`RoomCode`（默认随机 6 位 0x20–0x7E，可改）、`GamePort`（默认 5001）、`DiscoveryPort`（默认 47777）；「创建」→ 同进程 `LanHostMode.Start(options, Startup.Content, deferAdvertising:true)`：成功则把选项交给 `UI/LanHost.tscn` 并切场景；端口占用/非法值在面板 `ErrorLine` 显示并留在列表（不退出进程）。宿主启动后由 `UI/LanHost` 自加入、`Joined` 后 `BeginAdvertising()`（`LAN HOST READY` 由宿主打印、`LAN JOINED seat=0` 由大厅打印）。
- 加入/观战：行「加入」→ `JoinRequested` → `JoinCandidateAsync`；行「观战」→ `JoinSpectateRequested` → 同一加入路径 role=`HandshakeRoles.Spectator`（值 1、玩家 0，CR-M2T2C-15；只到大厅，画面归 T-4）；`Joined` 后隐藏列表、显示大厅面板（座位/人数/准备位/Ready/Start）。
- 房主：`Startup` 的 `--host` 分支 `LanHostMode.Start(options, Startup.Content, deferAdvertising:true)`（打印 `LAN HOST READY`）→ 切 `UI/LanHost.tscn`；`LanHost._Ready` 建 `NetworkLobby(role:0, content:Startup.Content)` 并用 `CreateLocal(127.0.0.1:GamePort, 房主 roomCode, ContentHash, …)` 自加入（`roomCode` 传房主码；`Welcome.playerToken` 保存供 T-3，不落盘）；`Joined` 后 `BeginAdvertising()` 并把人数/准备位写 `StatusLine`；`StartButton` 在 `Waiting && Players≥1` 时可用 → `SendStart()`；`Playing` → `LanMatch.Take` + 切 `LanGame`；5s 未 `Welcome`、`selfSeat≠0`、`Rejected/Failed` → 一行 stderr + `Quit(1)`（不重试、不降级）；`BeginAdvertising()` 失败（`DiscoveryStartError.PortInUse` 等）→ stderr `LAN HOST FAILED` + `Quit(1)`，保持 T-5 §1 的退出码契约。注意 `LAN HOST READY` 在 `Start` 后（监听成功）打印，发现端口冲突在 `BeginAdvertising` 才暴露，故可能 READY 后紧跟 FAILED 退 1；每进程 READY 恰一行的计数不变。
- 大厅变化同步发现应答：`LobbyChanged` 里调 `LanHostMode.SetAdvertisement((byte)payload.Players, payload.State == Playing)`，否则发现列表的 `Players/State` 恒 0。
- 生命周期：`LanMatch.Current` 由 `LanHost`/`UI/NetworkLobby` 设置，由 `LanGame` 或退出路径 Dispose；进程内 `Startup.Content` 只加载一次（宿主、握手哈希、渲染共用）；房主客户端与远端走完全相同的 `LanConnection→EventViewCore→LiveView→Build` 路径，禁止读 `GameSession/GameState`、禁止 `TableViewProjection.Project`。

### D6 牌桌最小扩展

- `Table.tscn` 每玩家块增 `HandCount`/`Revealed`/`StateMark` 三节点（名字固定，父节点沿用现有块）。
- `Render`：`HandCount` 写 `PlayerView.HandCount`（本座也写）；`Revealed` 用 `TileView` 画 `RevealedTiles`；`StateMark` 写 `SeatState/IsOnline`（在线空串、宽限「宽」、托管「托」、离线「离」）。
- `SamePlayer` 增 `SameTiles(current.RevealedTiles, next.RevealedTiles) && current.SeatState == next.SeatState && current.IsOnline == next.IsOnline`，否则这两类变化不重绘。
- `0x1A HorseRevealed` 只入数据模型（`LiveView` 保存马牌），**不新增渲染节点**；公共区展示归 T-4/T-5。

## 5 事件与批细则

| type | 应用 | 落点 |
|---|---|---|
| 0x03/0x04 | 本座覆盖手牌、他家 count | 手牌 / `HandCount` |
| 0x10 RoundStarted | `RoundNo/BankerSeat/WallCount/DealerStreak` | 轮次/庄/余牌 |
| 0x11 TurnStarted | 当前座 + `DeadlineTick` | 高亮/倒计时 |
| 0x12 Drew | 该座 +1 张数；本座 `tileId≥0` 入牌，他家 `tileId=-1` 不入牌 | 手牌/张数 |
| 0x13 Discarded | 该座 −1 张数；本座按 `tileId` 从手牌移除 | 弃牌/张数 |
| 0x14 Meld | 副露入区；该座按 `MeldKind` 扣手牌（本座才扣牌面，§4 D3 表） | 副露/张数 |
| 0x15 RequestOpened | 本座记 `OpenRequest(RequestId, Allowed, DeadlineTick)`（`Allowed` 已是服务端收窄值） | 按钮 |
| 0x16 RequestClosed | 按 `RequestId` 关闭（`Answered/TimedOut/Cancelled` 都关） | 按钮复位 |
| 0x17 RoundEnded | 分数/动作 → `RoundResult` | `ResultOverlay` |
| 0x18 GameEnded | 总分/名次 → `GameResult` | 终局层 |
| 0x19 SeatStateChanged | `SeatState` 0–3 | `StateMark` |
| 0x1A HorseRevealed | 只存数据 | 无（T-4/T-5） |
| 0x1B Reveal | 该座手牌 → `RevealedTiles` | `Revealed` |
| 0x1C HandCount | 该座张数覆盖 | `HandCount` |
| Sync kind 4 | 大厅五字段 | 大厅层 |
| Sync 0–3 | 记录并忽略（T-3 消费） | 无 |

注：`0x1C` 当前无生产方（CR-03/CR-M2T2-16）；玩家张数由 0x03/0x04 起算（本座 `TileIds.Length`、他座载荷 count；两形态由可见性策略定长，CR-M2T2C-10），`0x1C` 到则以它为准。

## 6 命令上行

- 线上 `Command`（`FrameCodec.WriteCommand`）**21B**：`requestId i64`、`clientSeq i64`、`verb u8`、`slot u16`、`cardId u16`；**无 seat**（`CommandIngress` 按连接绑定座位补齐）。
- `GameCommand` 内存结构：`Seq = clientSeq`、`Seat` 由宿主填、`ReceivedTick` 由服务端取会话 tick（客户端不填）。
- `requestId` 来自 `RequestOpened.RequestId`（服务端发放）；大厅 verb 6/7 `requestId=0`、`clientSeq` 递增。
- 字段：`Discard` → `slot=HandSlot`、`cardId=Id`；`Pong/Kong/Win/Pass` → `slot=0`、`cardId=0`。
- 门禁：`IsAllowed(Allowed, verb)` 且 `!NeedsResync`；发出后同请求禁点至 `RequestClosed`；无预测/回滚/重发；`clientSeq` 每连接从 1 单调（客户端自律）。

## 7 判据 C1–C12

| 编号 | 判据 |
|---|---|
| C1 | `StreamSubFrameReader`（两档）/`BatchFrameReader` 单测全绿；长度表与 §4 D1 一致；`GameEnded` 变长按 `payload[20]`；上限 65517 |
| C2 | 回放：`ReplayValidation` 委托后 M1 回放用例全绿（含 0x04 拒收）；实时：`LiveView` 由 §8 回放探针 + §9 双进程手工链取证（无 Client 单测） |
| C3 | 本座手牌只由本座 0x03/0x04/0x12/0x13/0x14 重建；他家张数按 §4 D3 表；0x1B 只写揭示；`Table` 三节点存在、`SamePlayer` 覆盖三类变化，宽限/揭示帧后文本变化（探针） |
| C4 | 整批已应用（`seqBase+count−1 ≤ LastAppliedSeq`）丢弃且不 Ack；重复/回退同此；前向跳号按「跳过本流不可见帧」处理——整批应用、`LastAppliedSeq` 前进、照常 Ack、不置 `NeedsResync`（CR-M2T2C-20）；`NeedsResync` 只由真实故障置位，置位后按 `desync` 关连接回大厅（不永久「同步中」）；`ApplyHistory` 补齐后清除并可继续 |
| C5 | 命令 `requestId` 等于当前 `RequestOpened.RequestId`（抓包）；verb 仅 1–5；未 allowed 无帧；同请求只发一次；按钮 = 服务端收窄后的 `Allowed`（只能碰时杠不亮，探针） |
| C6 | 每批 Ack = `seqBase+count−1`、仅应用成功后发；5s Ping；双进程挂机 >15s 不掉线；无 `ack-out-of-range` |
| C7 | 无参启动→主界面「局域网游玩」→列表（创建/加入/观战/手动 IP）→大厅→对局；单机按钮直接进 `LocalGame`；观战 Playing 后仍留大厅；`--join/--spectate` 仅开发快捷方式，与 UI 路径等价 |
| C8 | 双进程/两机 2 真人 + 2 Bot 完成 ≥1 局（`RoundEnded`→第 2 局 `RoundStarted`），**双方**桌面与输入一致；房主与远端同路径 |
| C9 | 单机玩法（`LocalGame` 场景与对局）不回归；`--smoke`/`--autoplay`/回放播放照常；启动入口改为菜单（`run.md`/`play.md`/`client.md:7` 同批更新，CR-07）；全量单测 0 失败 |
| C10 | 不新增帧类型/verb；`0x03/0x04` 无顶层帧；无观战渲染、无重连追帧、无 AOT |
| C11 | 房主（UI 创建）：主界面→局域网→创建房间→切房主窗口→`LAN HOST READY`→5s 内 `LAN JOINED seat=0`（唯一一次，由 `NetworkLobby` 打印）→ 大厅人数/准备位可见 → `Start` 可点；创建失败（端口占用/非法值）在创建面板显示且不退出；自加入失败/座位非 0/广播失败 → 一行 stderr + 退出 1；结构判据：`UI/LanHost.cs`、`UI/NetworkLobby.cs`、`LanGame.cs` 与共享模块 `LanConnection`/`LiveView`/`EventViewCore` grep 不到 `GameSession`/`GameState`/`Project(`（排除 `LocalGame.cs`）；运行判据：同一批事件下房主与远端渲染一致；`ContentCatalog.Load` 入口临时日志计数 1（验收后移除） |
| C12 | 本页、master、T-5 步 1–2、`architecture`/`client` 页、预算、台账续号、CR 表齐全（CR-01…21） |

## 8 测试与门禁

| 证据 | 内容 | 数量 |
|---|---|---|
| `Session/Stream/StreamSubFrameReaderTests.cs` | 长度表、两档过滤、变长、三档策略 | 11 例 |
| `Session/Stream/BatchFrameReaderTests.cs` | 批头/子帧/边界、混合批 | 10 例 |
| `Session/Requests/AllowedNarrowingTests.cs` | 收窄：可碰时无 Kong、可杠时有；拒绝原因仍是「当前局面不允许明杠」 | 5 例 |
| `Session/Replay/*`（既有，回填） | 委托后全绿（含 0x04 拒收） | 既有全量 |
| Godot 回放探针 | `--replay <既有 .mjr>`（`build/replays/` 下任一录制文件）：`REPLAY READY` + 画面人工核对（Client 无自动测试） | 1 次 |
| 双进程手工链 | §9 | 1 次 |

门禁：`dotnet build Mahjong.sln -warnaserror --no-incremental`、`dotnet test Mahjong.sln`、`pwsh -File tools/doc-gate/doc-gate.ps1 -Fail`。

## 9 手工验收链

同机双进程即可（`127.0.0.1`）；两机时换内网 IP。人数按本节 2 真人 + 2 Bot；T-5 §3 步 2 的 4 真人链是本链再加 2 台客户端（座位约定相同：`seat=0` 为房主）。

| 步 | 操作 | 期望 |
|---|---|---|
| 1 | 机器 A 普通启动 → 主界面「局域网游玩」→ 列表点「创建房间」（默认房间码/端口） | 面板关闭、切房主窗口；`LAN HOST READY port=5001` + `LAN JOINED seat=0`；大厅 1/4、Start 可点 |
| 2 | 机器 B 普通启动 → 主界面「局域网游玩」→ 列表见到 A 房 → 点「加入」 | B 打印 `LAN JOINED seat=1`；两侧大厅 2/4、房主 0 |
| 3 | A 在房主窗口点「开始对局」 | 切牌桌（其余 2 座 Bot）；`Sync kind 4` 转对局中 |
| 4 | 双方按提示出牌/响应 | 手牌、弃牌、副露、分数、张数、按钮一致 |
| 5 | 打至 `RoundEnded` 并进第 2 局 | 结算显示、`RoundStarted` 后继续；无断线、无 ack 越界 |

## 10 风险与已排除

- 无 Client 自动测试：回放探针（C9）与手工链是唯一证据；`EventViewCore` 抽取只搬实现、`ReplayView.Build` 不共享张数/揭示，若探针红则回退为 `LiveView` 内部组合 `ReplayView` 实例。
- 房主自加入：广播延后到 `Joined` 成功；手动 IP 毫秒级竞态仍可能先占座位 0 → 失败退出 1（不重试）。
- 线程：读循环后台，UI 更新一律 `Callable.From(...).CallDeferred()`；不跨线程读视图。
- 背压：只消费；Ack 每批一次（应用后）；不做本地重放（T-3）。
- 不做：观战画面/全知（T-4）、追帧与 `detached/attached` 调度（T-3 调用 `ApplyHistory`）、AOT/两机九步链（T-5）、UI 成品化（M4）。

## 11 文档登记与 CR

实现批同批更新：`docs/architecture.md`（客户端镜像/输入出口）、`docs/subsystems/client.md`（局域网控制器、命令上行、`MeldKind` 扣减表）、`docs/cookbook/run.md`/`play.md` 与 `client.md:7`（启动入口改为菜单，CR-07）、`docs/cookbook/lan.md`（T-5 建页并入手工链）、本页实施记录、[M2 master](../M2-局域网.md) T-2c 状态、`docs/reference/mutation-ledger.md` 续当前末号（未跑）、预算 json/baseline；AOT 入口归 T-5。

| CR | 内容 | 状态 |
|---|---|---|
| `CR-M2T2C-01` | T-5 依赖列/§3 步 1–2/§6 A-1/§8 实施前置随本任务同步 | 已同步 |
| `CR-M2T2C-02` | `Deal/HandSync` 无顶层帧类型、可作 Batch 子帧；T-1 §2 与 protocol §3:44-45 的措辞由实施批修订（含 `0x1C` 唯一来源改「起算」） | 记录 |
| `CR-M2T2C-03` | `0x1C` 生产方仍归 T-4/T-5（CR-M2T2-16），玩家路径不依赖 | 记录 |
| `CR-M2T2C-04` | `RequestOpened.Allowed` 仅 emit 时按 verifier 收窄；`PendingRequest.Allowed` 与拒绝原因不变 | 记录 |
| `CR-M2T2C-05` | `LiveView.ApplyHistory` 由本任务实现；T-3 只调用 | 记录 |
| `CR-M2T2C-06` | `MeldKind` 手牌扣减表落 `client.md`（protocol 措辞归 CR-02） | 记录 |
| `CR-M2T2C-07` | 普通启动改菜单：`run.md`/`play.md`/`client.md:7` 的「自动进入 LocalGame」同批改写；`--smoke`/`--autoplay` 路径不变 | 记录 |
| `CR-M2T2C-08` | `Mahjong.Session.Stream` 公开面新增 `BatchFrame`/`BatchFrameReader`/`StreamSubFrameReader`/`SubFrameProfile`/`SubFrameError`，守卫测试 `StreamSurfaceTests` 的公开类型清单同批更新（只改测试，不改产品面） | 已闭环（U1-r2 完成、R-U1-r3 PASS） |
| `CR-M2T2C-09` | U2 全量回归失败项仅由 U1 公开面新增引起，与 `GameSession` 收窄无关 | 已闭环（R-U2 PASS） |
| `CR-M2T2C-10` | 手牌类子帧定长：`Deal/HandSync` 有「本座全量 2+2×count / 他座与观战降级 2B」两形态，解码端加 `VisibilityPolicy` 按 `CanSeeTileOf(seat)` 定长；不改线上字节、不改 T-2 编码器、不加带内标记 | 已实施并闭环（U1-r3 + U1-r4，R-U1-r3 PASS） |
| `CR-M2T2C-11` | U1-r2 改 `StreamSurfaceTests.cs` 属 CR-08 的必然伴随（公开面清单同步），Lead 追认；同类契约外改动须先报 Lead | 已追认 |
| `CR-M2T2C-12` | 规格漂移：本页 §3 签名、§4 D1 长度表两形态、§8 用例数随 CR-10 修订；三参 `TryDecode` 全景默认重载已删，四参为唯一入口 | 已修订（U7b） |
| `CR-M2T2C-13` | 启动入口改菜单后 `tools/aot-smoke` 仍等 `LOCAL READY`，随 AOT 入口归 T-5 | 承接 T-5 |
| `CR-M2T2C-14` | 全量 `dotnet test` 首跑偶发 `ReplaySeekBenchmarkTests`/`ReplayMemoryBenchmarkTests` 基准门抖动，`--no-build` 重跑即绿；非本批改动引起 | 记录（U6/U7 均复现过） |
| `CR-M2T2C-15` | 观战角色常量：`HandshakeRoles.Spectator = 1`（玩家 0），§4 D5 原写「role=2」按代码修订 | 已闭环 |
| `CR-M2T2C-16` | 创建面板端口冲突：`GamePort` 占用在 `ErrorLine` 承接，`DiscoveryPort` 冲突到 `BeginAdvertising` 才暴露（可 READY 后紧跟 FAILED 退 1）；维持现状 | 已裁决（无改动） |
| `CR-M2T2C-17` | `LiveView` 构造签名为 `LiveView(ContentCatalog, Action<long>)`，§4 D3 按实际修订 | 已闭环 |
| `CR-M2T2C-18` | `ReplayView.SkippedFrameCount` 对 `0x1B/0x1C` 改为交事件内核处理，计数可能变小，`Build` 输出不变 | 已闭环 |
| `CR-M2T2C-19` | 结算层只登记 `Continue/Back`；`RestartButton` 节点保留但隐藏——LAN 无重开语义，登记即死按钮 | 已闭环 |
| `CR-M2T2C-20` | 座位流 seq 天然跳号（不可见帧整帧跳过、不占 seq）；客户端把前向跳号按「跳过不可见帧」处理并照常 Ack，`NeedsResync` 只留真实故障 | 已实施并闭环 |
| `CR-M2T2C-21` | 列表加入/观战端点错位：`RoomCandidate.EndPoints` 是发现应答来源端点（UDP 47777），`RoomJoinClient` 未取 `candidate.GamePort` → 加入必失败；改的是 T-2/T-1 旧产物，待用户拍板 | 待用户拍板 |

## 实施记录

### 交付（D1–D6）

- D1 子帧与批解码：`Mahjong.Session.Stream` 收五个公开类型（CR-08）；子帧长度表 14 类 15 事件，`Deal/HandSync` 按本流可见性策略定两形态；`ReplayValidation` 只委托读取器，段名与错误文案留在回放类。
- D2 `LanConnection`：已握手连接的唯一读循环与写出，16 批交接 ring + 8 批实时队列，坏帧 `protocol-error`、溢出 `desync`，连接不持 seq；`NetworkLobby.Detach()` 移交所有权，`LanMatch` 单口释放。
- D3 `EventViewCore` + `LiveView`：事件应用内核从 `ReplayView` 抽出（`Build` 语义不变），`LiveView` 持 `LastAppliedSeq`、Ack 出口与 §4 D3 的张数表，`Build(0–3)` 旋转、`Build(255)` 抛。
- D4 `LanGame`：六步帧序照 `LocalGame`，输入先过 `TableViewProjection.IsAllowed` 再上行 `Command`（线上 21B、无 seat），`slot/cardId` 按 §6 取值，结算层、失步与断线各自收敛。
- D5 入口与房主：`Startup` 根 `Control` 菜单、`LanUiMode` 四态、`Content` 懒加载单例；Browse 列表含创建面板与行内入口；房主经 `RoomCandidate.CreateLocal` 自加入、`Joined` 后 `BeginAdvertising()`，失败一行 stderr + 退出 1。
- D6 `Table`：每玩家块 `HandCount`/`Revealed`/`StateMark` 三节点，`SamePlayer` 增揭示/座位状态/在线三比较；`0x1A` 只入数据模型、无渲染节点。

### 验收（真跑，退出码与计数）

| 命令 | 退出码 | 计数 |
|---|---|---|
| `dotnet build Mahjong.sln -warnaserror --no-incremental` | 0 | 0 警告 / 0 错误 |
| `dotnet test Mahjong.sln --no-build` | 0 | 通过 1577 / 失败 0 / 跳过 0 |
| `dotnet test Mahjong.sln --no-build --filter "FullyQualifiedName~StreamSubFrameReaderTests\|FullyQualifiedName~BatchFrameReaderTests"` | 0 | 通过 57 / 失败 0（21 用例 = 11 + 10） |
| `dotnet test Mahjong.sln --no-build --filter "FullyQualifiedName~AllowedNarrowingTests"` | 0 | 通过 5 / 失败 0 |
| `dotnet test Mahjong.sln --no-build --filter "FullyQualifiedName~Replay"` | 0 | 通过 139 / 失败 0 |
| `pwsh -File tools/doc-gate/doc-gate.ps1 -Fail` | 0 | 0 errors / 24 warnings（169 文件） |
| `pwsh -File .agent-work/m2t2c/check-U7.ps1` | 0 | 50 PASS / 0 FAIL |

### 证据（相对路径）

- `.agent-work/m2t2c/evidence-r2/`：C11 全 UI 房主链（`run-A.md`）、C7 列表加入/观战失败与手动 IP 反证（`run-C.md`、`run-C-netstat.txt`）。
- `.agent-work/m2t2c/evidence-r3/`：C8 双进程（`run-C8.md`、`run-C8-events.log`、`run-C8-markers.txt`、14 张截图）。
- `.agent-work/m2t2c/` 的 `handoff-U*.md`、`review-R-U*.md`、`check-U*.ps1`。

### 与规格差异（CR-08…CR-21，逐条见 §11）

- 手牌两形态定长（CR-10）、公开面清单同步（CR-08）、契约外测试改动（CR-11）、签名/长度表/用例数（CR-12）；三参全景默认重载删除。
- 签名与回放计数口径（CR-17/CR-18）、跳号即可见性过滤（CR-20）、结算层只登记 `Continue/Back`（CR-19）、观战角色 `Spectator=1`（CR-15）、端口冲突维持现状（CR-16）、基准抖动（CR-14）。
- C7 根因：列表候选 `EndPoints` 是发现来源端点（UDP 47777），`RoomJoinClient` 未取 `candidate.GamePort`；手动 IP 同房主成功（CR-21，改 T-2/T-1 旧产物）。

### 未跑与承接

- C7 未过：CR-21 待用户拍板，本批不改 T-2 旧产物；修后重跑列表「加入」与「观战」两条 UI 路径。
- C8 PARTIAL：第 1 局 `RoundEnded`=1、第 2 局 `RoundStarted`=1，两侧桌面一致、`LAN DESYNC`/`ack-out-of-range` 均 0；缺的一侧是 seat=1 真人点击——取证会话锁定、OS 级注入被锁屏遮挡层拦下，其 10 张弃牌由规则内 60s 回合超时自动出牌推进（`evidence-r3/run-C8.md` §5.2）。
- F5（结算层跨局错配）代码级已修（`RoundStarted` 清 `RoundResult`），运行态未复验。
- 两机（内网 IP）链未跑，本批取证是同机双进程。
- 变异台账 ML-237 起登记「未跑」；本批不执行变异矩阵。
- AOT 入口与两机九步链归 T-5；`tools/aot-smoke` 的 `LOCAL READY` 断言随 CR-13 归 T-5。
- 观战画面/全知归 T-4，重连追帧（`ApplyHistory` 调用方）归 T-3，`0x1C` 生产方归 T-4/T-5。

### 空白表回填（CONTRACT §9）

- 规格漂移（CR-M2T2C-12）：§3 签名、§4 D1 两形态长度表、§8 用例数按实现修订，本页记实际计数。
- 三参 `TryDecode` 全景默认重载：已删，定义点唯一（四参）、调用点全带策略。
