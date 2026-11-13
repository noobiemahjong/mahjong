# T-2c 客户端网络镜像与输入接线（实施规格）

状态：见任务表
依赖：[T-2](T-2-传输与会话宿主.md)；视图与输入复用 M0.2 [client §1](../../subsystems/client.md#1-启动与场景)/[§3](../../subsystems/client.md#3-视图投影) 与 M1 回放视图（[M1 T-1](../M1/T-1-SessionStream正式化.md#1-类型与接口)）
对应 master：[M2](../M2-局域网.md)
验收：L2——`dotnet build Mahjong.sln -warnaserror --no-incremental` 0 警告 0 错误、全量单测 0 失败、doc-gate 0 errors；两机（或同机双进程）2 真人 + 2 Bot 完成 ≥1 局并可继续；C1–C12 全过。

## 1 本篇解决什么

T-2 §7 只交付占位大厅（`LanHost`/`NetworkLobby`），没有把 `Batch`/`Sync` 帧变成牌桌，也没有把点击变成 `Command` 上行；而 [T-3 §3](T-3-重连与托管.md#3-宽限与-bot-托管) 的客户端 `detached`/`attached` 追帧、[T-4 §3](T-4-观战.md#3-可见性与流选择) 的观战投影、[T-5 §3](T-5-收口.md#3-手工验收链) 步 2 的「首局 `RoundEnded`、连打 8 局」都以该能力已存在为前提。M2 五篇规格没有任务拥有它，T-5 手工链按现状不可执行；本篇补这一段，使 LAN 真正可玩。

协议零改动：复用 T-2 帧表与 `0x10`–`0x1C` 事件，不新增帧类型与 `CommandVerb`。声明的架构依据：[DESIGN §7.1](../../DESIGN.md)（Mirror 职责）、[§7.2](../../DESIGN.md)（追帧）；本页不重述设计理由。

## 2 现有资产与复用锚点（开工前先读，全部已在仓内）

| 资产 | 位置 / 符号 | 本任务怎么用 | 约束 |
|---|---|---|---|
| 牌桌视图 | `res://Table.tscn`；`View/Table.cs` 的 `Render(TableViewState)` | 对局渲染唯一入口 | 不改节点名与渲染逻辑 |
| 视图状态 | `View/TableViewState.cs`：`TableViewState(RoundNo, ViewerSeat, WallCount, Players, Hand, SelectedTileId, EnabledActions, StatusLine)`、`PlayerView(...13 字段)`、`HandTileView(Id, Label, IsJoker, HandSlot)` | `LiveView.Build` 的返回类型 | 只读；字段只增不改 |
| 回放视图 | `View/ReplayView.cs`：`ApplyRange(IReadOnlyList<ReplayFrame>)`、`Build()`、`Reset()`、`SkippedFrameCount`；`Session/Replay/ReplayFrame.cs`：`(int FrameIndex, StreamEventKind Kind, ReadOnlyMemory<byte> Payload)` | 抽出事件应用核心，回放与实时共用 | 公开面不变；M1 金标回放是回归闸 |
| 本地投影 | `View/TableViewProjection.Project(GameSession, byte viewerSeat)` | 只作单机参考，LAN 不复用（无 `GameSession`） | 不动 |
| 输入 | `Input/InputRouter.cs`（`InputRouter(GameSession, byte)`、`SubmitVerb(CommandVerb, int handSlot)`、`SubmitDiscard(int)`）、`Input/ClickRouter.cs` | 抽 `ICommandSink`，保留旧构造重载 | 单机行为零变化 |
| 大厅客户端 | `Client/Network/NetworkLobby.cs`：`JoinAsync`/`JoinCandidateAsync`、事件 `Joined/Rejected/Failed/LobbyChanged/Closed`、`Connection`、`AttachRoomList`、`SendReady`/`SendStart`；`LanJoinOptions(IPAddress, int, byte)`、`JoinedMarkerPrefix` | 抽出 `LanConnection` 后保留既有行为 | 段注释与标记不改 |
| 房主宿主 | `Client/Network/LanHostMode.cs`：`LanHostMode.Start(LanHostOptions)`、`Host`、`GamePort`、`ReadyMarkerPrefix`、`TryUpdateLobbySettings`；`LanHostOptions(roomCode, discoveryPort, gamePort)` | 房主自加入；宿主生命周期沿用 | 不改发现/宿主实现 |
| 房间列表 | `Client/Network/RoomList.cs`：`event JoinRequested(RoomCandidate, string)`、`OnConnectResult(bool, string?)` | 普通启动入口接到大厅 | 不改行模型 |
| 编解码 | `Core/Protocol`：`FrameCodec`（`WriteCommand/WriteAck/WritePing/TryParseCommand/TryParseAck/TryParsePing`、`FrameTypes`）、`BatchEncoder`、`SyncEncoder`、`HandshakeCodec`、`ProtocolMessages` | `BatchCodec` 与服务端对称；客户端写入口已具备 | 不改布局 |
| 加入路径 | `Session/Network/RoomJoinClient.cs`：`JoinAsync(candidate, RoomJoinRequest, ct)` → Joined/Rejected/Failed | 候选端点顺序、2s/5s | 不改 |
| 心跳 | `Session/Network/HeartbeatMonitor.cs`（`Next`/`IsDead`，5s/15s）；`Mahjong.Session.csproj` 已放行 `InternalsVisibleTo("Mahjong.Client")` | 大厅与对局共用同一语义 | 不得再扩 IVT |
| 启动 | `Startup.cs`：`HostOptions`/`HostMode`/`JoinOptions`、`HasArgument/ParseOptionValue/OptionValue`、`LanHostScenePath`/`NetworkLobbyScenePath` | 菜单与场景切换 | 优先级 D-M2-54 不变 |
| 字体 | `UiFont.Apply(this)` | 所有新场景首行 | 不写死字体/颜色/`.ttf` |

## 3 交付块 D1–D5

### D1 `BatchCodec`（`Mahjong.Core/Protocol/BatchCodec.cs`，新建）

```csharp
public static class BatchCodec
{
    public const int HeaderBytes = 18;   // tick i64 + seqBase i64 + count u16
    public static bool TryDecode(ReadOnlySpan<byte> payload, out long tick, out long seqBase, out ushort count);
    public static bool TryReadSubFrame(ReadOnlySpan<byte> payload, int offset, out int consumed, out byte eventType, out ReadOnlySpan<byte> framePayload);
}
```

- 与服务端 `BatchEncoder.Write` 互为逆运算；单帧 payload 上限 `FrameCodec.MaxPayloadBytes`；截断、`count` 与实际子帧数不符、`eventType` 未知（不是 `0x10`–`0x1C`）均返回 false。
- 新增 `Mahjong.Tests/Session/Network/BatchDecodeTests.cs`（6 例：18B 头金标、`count=0`、截断、子帧切片与顺序、大 payload、`BatchEncoder`↔`BatchCodec` 往返）。
- 判据：C1。

### D2 `LanConnection`（`Mahjong.Client/Network/LanConnection.cs`，新建；`NetworkLobby` 改为使用它）

- 职责：一条已握手连接上的帧读循环、`Batch`/`Sync`/`Pong`/`Reject?（握手后不出现）`分发、Ack、5s Ping/15s 判死、关闭单口；大厅与对局**共用同一实例**，不重建连接。
- 公开面（只增）：`SelfSeat`、`TickRate`、`LastAppliedSeq`、`event BatchReceived(long tick, long seqBase, IReadOnlyList<(byte EventType, ReadOnlyMemory<byte> Payload)>)`、`event SyncReceived(byte kind, ReadOnlyMemory<byte> payload)`、`event Closed`、`SendCommandAsync`、`SendAckAsync`、`IAsyncDisposable`。
- 线程：读循环在后台 `Task`；事件只在后台线程触发，UI 订阅方必须 `CallDeferred` 回主线程（沿用 `NetworkLobby` 现有写法）；ACK 用 `seqBase + count - 1`；每批一 Ack，Ping 5s。
- `NetworkLobby` 现有事件与标记（`LAN JOINED seat=`）行为不变，只是改为委托 `LanConnection`。
- 判据：C2、C6。

### D3 `EventViewCore` + `LiveView`（`Mahjong.Client/View/EventViewCore.cs`、`LiveView.cs`，新建；`ReplayView` 改内部实现）

- `EventViewCore`：把 `ReplayView` 的「逐事件读载荷 → 累积视图状态」抽成客户端内部核心，`ReplayView` 与 `LiveView` 共用；`ReplayView` 公开面与回放金标行为不变。
- `LiveView` 公开面：
  ```csharp
  public sealed class LiveView(ContentCatalog content)
  {
      public bool NeedsResync { get; }
      public void ApplyBatch(long tick, long seqBase, IReadOnlyList<(byte EventType, ReadOnlyMemory<byte> Payload)> frames);
      public void ApplySync(byte kind, ReadOnlyMemory<byte> payload);
      public void ApplyHistory(IReadOnlyList<StreamFrame> frames);   // T-3 追帧入口，本任务只落空接口与状态位
      public TableViewState Build(byte viewerSeat);                  // 0–3 旋转；255 归 T-4
  }
  ```
- 逐事件规则与降级见 §4；结算揭示 `0x1B`、他家张数 `0x1C` 必须落地。
- 判据：C2、C3、C4。

### D4 输入上行与对局控制器（`Client/Input/ICommandSink.cs`、`Client/Network/NetworkCommandSink.cs`、`Client/Network/LanGame.cs`、`res://LanGame.tscn`，新建）

- `ICommandSink`：`bool TrySubmit(CommandVerb verb, ushort slot, ushort cardId, out long requestId)`；`LocalCommandSink(GameSession, byte)` 包住现有 `session.Submit`；`NetworkCommandSink(LanConnection, nextRequestId, nextClientSeq)` 组 `CommandMessage` 并 `FrameCodec.WriteCommand` 发送。
- `InputRouter` 增构造 `InputRouter(ICommandSink sink, byte seat)`，旧构造 `InputRouter(GameSession, byte)` 转发到 `LocalCommandSink`；`SubmitVerb`/`SubmitDiscard` 语义不变（请求 id 由 sink 分配）。
- `LanGame`：实例 `res://Table.tscn`；每帧 `LiveView.Build(SelfSeat)` → `Table.Render`；`ClickRouter` 接牌/按钮 → `InputRouter`；`EnabledActions` 取本座 open request 的 `allowedVerbs`；状态行显示轮次/剩余/座位状态。
- `res://LanGame.tscn`：`Control` 根 + `Table` 实例 + `StatusLine` 标签；节点名沿用 `LocalGame` 的 `Table`/`StatusLine` 口径，便于复用。
- 判据：C5。

### D5 场景与入口（`Startup.cs`/`Startup.tscn`、`NetworkLobby`、`LanHostMode` 接线）

- `Startup`：普通启动改「最小菜单」场景（单机 / 局域网 / 退出；`Control` + 三个按钮，中文经 `UiFont.Apply`）；单机仍 `res://LocalGame.tscn`，局域网 `res://Network/RoomList.tscn`；带 `--host/--join/--spectate/--autoplay/--smoke/--replay` 时跳过菜单，行为与优先级不变。
- 加入流程：`RoomList.JoinRequested(candidate, password)` → `NetworkLobby.JoinCandidateAsync` → `Welcome` 后进大厅；`LobbyChanged` 见 `Playing` → 切 `res://LanGame.tscn` 并移交 `LanConnection`、`SelfSeat`、`TickRate`、`ContentCatalog`（经 `Startup` 静态字段或场景参数，二选一写进实现记录）。
- `--join`：直连后与 RoomList 同一路径（大厅→对局）。
- `--spectate`：只到大厅并保持连接；观战画面归 T-4。
- **房主自加入**：`LanHostMode.Start` 成功（已打印 `LAN HOST READY port=<p>`）后，同一进程再建一个客户端连接 `127.0.0.1:<p>`（`Hello` role=0、token 全 0、name=房主名），5s 内无 `Welcome` 或 `selfSeat != 0` → 一行 stderr + `Quit(1)`；成功后房主窗口打印 `LAN JOINED seat=0` 并进牌桌，由座位 0 发 verb 6 开局。宿主与客户端共用同一 `ContentCatalog`，禁止第二份加载。
- 对局结束：`GameEnded` 显示结算与返回按钮（返回大厅/退出）；重开与重连归 T-3。
- 判据：C7、C11。

## 4 帧与事件应用细则

订阅方只经 `LanConnection` 拿已解码子帧；`LiveView` 负责全部状态转移，非法载荷按回放口径跳过该事件（不抛给宿主）。

| eventType | 应用（本座 / 他家） | 视图影响 |
|---|---|---|
| 0x10 RoundStarted | `roundNo/bankerSeat/wallCount/dealerStreak` | 轮次、庄家、余牌 |
| 0x11 TurnStarted | 当前座 + `deadlineTick` | 高亮、倒计时 |
| 0x12 Drew | 本座：`tileId` 真值入 `HandTiles`；他家：`tileId=-1` 不加牌 | 余牌、手牌 |
| 0x13 Discarded | 按 `tileId` 从本座手牌移除（他家无手牌可移） | 弃牌区、槽位 |
| 0x14 Meld | 副露加入、本座手牌移除对应牌；非法整条跳过 | 副露区 |
| 0x15 RequestOpened | 载荷 `requestId/seat/kind/allowedVerbs/deadline`；本座入 open 表 | 按钮启用、倒计时 |
| 0x16 RequestClosed | 关闭对应请求；`Answered` 带答案命令 | 按钮复位 |
| 0x17 RoundEnded | 分数增量、动作类型；本局结束 | 结算层 |
| 0x18 GameEnded | 总分、名次；对局结束 | 终局 |
| 0x19 SeatStateChanged | `SeatState` 0–3（在线/宽限/托管/离线） | 座位状态标记 |
| 0x1A HorseRevealed | 马座位与牌 id | 公共揭示区 |
| 0x1B Reveal | 结算点该座手牌序列（四家与观战同载荷） | `RevealedTiles` |
| 0x1C HandCount | `seat, count` 2B；他家张数唯一来源 | 他家 `HandCount` |
| `Sync` 0 | 庄家 seat | 庄家标记 |
| `Sync` 1 | 鬼牌 tileId | 鬼牌标记`IsJoker` |
| `Sync` 2 | `seat, state` | 座位状态 |
| `Sync` 3 | `serverTick` | 倒计时基准 |
| `Sync` 4 | 大厅五字段 | 由大厅层消费，对局中忽略 |

- 手牌：本座只由本座 `Deal/HandSync`（真实牌序列）与 `Drew` 重建；他家 `Deal/HandSync` 只给 count（T-2 降级），视图只更新张数。`HandSync` 为补同步入口（T-3 重放尾部可能用到），本任务实现应用、不产出。
- seq：应用 `LastAppliedSeq+1 .. seqBase+count-1`；`seq <= LastAppliedSeq` 丢弃；缺口置 `NeedsResync`（显示「同步中」、禁用输入），不跳帧硬应用；T-3 用 `ApplyHistory` 追帧后清除。
- 计时：`deadlineTick - serverTick` 换算剩余；本地时钟只刷新 UI，不推进逻辑。

## 5 输入语义

- 唯一出口 `ICommandSink`；只发 `CommandVerb` 1–5；`6/7` 仍由大厅层直写（T-2）。
- `requestId` 每连接从 1 单调；`clientSeq` 每连接从 1 单调 `long`；命令发出后同请求禁点，直到收到 `RequestClosed`。
- 无本地预测、无回滚、无命令确认（v1 无回执帧）；点击只在 `EnabledActions` 含该 verb 且 `!NeedsResync` 时生效。
- 弃牌槽位用 `HandTileView.HandSlot`，不用展示序号。

## 6 测试与验收

| 证据 | 断言点 | 数量 |
|---|---|---|
| `Session/Network/BatchDecodeTests.cs` | C1 的 6 项 | 6 例 |
| M1 `Session/Replay/*`（既有，回填） | 视图核心抽取后金标回放、损坏跳过、批次展开全绿 | 既有全量 |
| Godot 探针（`.agent-work/<本批>/evidence/`） | 双窗口 2 人 + 2 Bot：桌面一致、按钮态、`0x1B/0x1C` 展示、Ack 无掉线 | 截图 + 日志 |
| 手工链（§7） | C8 的 ≥1 局与继续 | 记录 |

- 客户端逻辑不可被 `Mahjong.Tests` 引用（D-M2-02），不写假单测；用探针 + 手工链取证。
- 门禁：`dotnet build Mahjong.sln -warnaserror --no-incremental`、`dotnet test Mahjong.sln`、`pwsh -File tools/doc-gate/doc-gate.ps1 -Fail`。

## 7 手工验收链

同机双进程可替代两机（IP 用 `127.0.0.1`）；两机时第二步换内网 IP；标记拼写以 [T-5 §1](T-5-收口.md#1-启动参数与日志标记) 为唯一口径。

| 步 | 操作 | 期望 |
|---|---|---|
| 1 | 机器 A `--host --room ABCDEF --discovery-port 47777 --game-port 5001` | 1 行 `LAN HOST READY port=5001` + 1 行 `LAN JOINED seat=0`；房主窗口进牌桌 |
| 2 | 机器 B 普通启动 → 局域网 → 列表 `Join`（或 `--join <ip> --game-port 5001`） | `LAN JOINED seat=1`；大厅人数 2/4、房主 0 |
| 3 | A 在牌桌点「开始对局」（座位 0 发 verb 6） | 两窗口进牌桌；其余座位 Bot 补齐 |
| 4 | 双方按提示出牌/响应 | 手牌、弃牌、副露、分数四端一致；按钮只在允许时亮 |
| 5 | 打至 `RoundEnded` 并进第 2 局 | 结算显示、`RoundStarted` 后继续；无断线、无 ack 越界 |

## 8 判据 C1–C12

| 编号 | 判据 |
|---|---|
| C1 | `BatchCodec`：18B 头、小端 `tick/seqBase/count`、子帧切片、截断/超限/未知 eventType 返回 false；`BatchDecodeTests` 全绿 |
| C2 | 实时视图覆盖 `0x10`–`0x1C` 与 `Sync` 0–3；M1 金标回放全绿（核心抽取不回归） |
| C3 | 本座手牌只由本座 `Deal/HandSync/Drew` 重建；他家只有 `0x1C` 张数；`0x1B` 只在结算点填 `RevealedTiles` |
| C4 | `seqBase+i` 连续应用、重复/回退帧丢弃、缺口置 `NeedsResync` 且不硬跳 |
| C5 | 点击只发 verb 1–5；`requestId>0`、`clientSeq` 单调；仅本座 open request 的 `allowedVerbs` 可点；同请求禁重复点 |
| C6 | 每批 Ack = `seqBase+count-1`、5s Ping；与 T-2 宿主无 ack 越界、无 15s 判死 |
| C7 | 普通启动菜单→`RoomList`→大厅→对局；`--join` 同一路径；`--spectate` 只到大厅 |
| C8 | 两机（或双进程）2 真人 + 2 Bot 完成 ≥1 局（`RoundEnded`→第 2 局 `RoundStarted`），桌面与输入一致 |
| C9 | 单机 `LocalGame`、`--smoke`/`--autoplay`、M1 回放播放与金标不回归；全量单测 0 失败 |
| C10 | 范围守门：不新增帧类型/`CommandVerb`；无观战画面、无重连追帧、无 AOT |
| C11 | 房主自加入：`LAN HOST READY` 后 5s 内 `LAN JOINED seat=0`；失败退出 1 且一行 stderr；房主窗口可发 verb 6 |
| C12 | 文档与登记：本页、master、T-5 依赖与步 1–2、architecture/client 页、预算 json/baseline、台账续号（结果「未跑」） |

## 9 实施顺序与停止条件

1. D1 → `dotnet build` + `BatchDecodeTests`；2. D2 → build + 既有大厅/回环用例；3. D3 → build + M1 回放全量；4. D4 → build + 手工探针（单窗口连本机 host）；5. D5 → build + §7 手工链；最后文档与登记。
- 每块结束必须 build 0 警告 + 对应测试 0 失败；不得把两块并成一块交付。
- 到 80 步 / 150K 未完成：交接单首行标「未完成：缺哪几项」，不续、不把半成品当结论。
- 任一块发现 T-2/T-3/T-4 的事实与本文不一致：不改旧产物，记 `CR-M2T2C-n` 报 Lead。

## 10 风险与已排除方案

- **ReplayView 抽取风险**：M1 金标回放是回归闸（C2/C9），抽取只搬移实现、不改公开面；若金标红则回退按「新增 `LiveView` 复用 `ReplayView` 实例」的备选（不双份规则）。
- **房主自加入失败**：端口/内容哈希/握手链任一失败 → 退出 1；不重试、不降级为「只看不玩」。
- **线程**：读循环在后台；任何 `Control` 更新必须 `CallDeferred`；不跨线程读视图状态。
- **背压**：客户端只消费不产出大流量；Ack 每批一次；不实现本地缓冲重放（T-3）。
- **不做**：观战画面/全知（T-4）、追帧与 `detached/attached` 计时（T-3）、AOT 与两机九步链（T-5）、UI 成品化（M4）。

## 11 文档与登记

实现批同批更新：`docs/architecture.md` Seam（客户端镜像/输入出口）、`docs/subsystems/client.md`（局域网对局控制器与 `ICommandSink`）、`docs/cookbook/lan.md`（T-5 建页时并入手工链）、本页实施记录、[M2 master](../M2-局域网.md) T-2c 状态、`docs/reference/mutation-ledger.md` 续号（结果「未跑」）、`doc-budgets.json` 与 baseline；AOT 入口归 T-5。

跨页：本任务已同步 [T-5](T-5-收口.md) 的依赖列、§3 步 1/步 2 与 §6 A-1、§8 实施前置（同批提交）；`CR-M2T2C-01` 由该同步关闭，不再待办。

## 实施记录

未开工。
