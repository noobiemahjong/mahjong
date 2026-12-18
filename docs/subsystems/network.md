# Network 子系统（局域网发现、传输、宿主、重连与观战）

> 落点：`src/Mahjong.Core/Protocol/`、`src/Mahjong.Session/Network/`、`src/Mahjong.Client/Network/`。协议字节格式见 [protocol.md](../specs/protocol.md)，发现报文见 [discovery.md](../specs/discovery.md)。

## 1. 发现（`Mahjong.Session.Network.Discovery`）

- 公开面：`IRoomAdvertisement`（13 属性含 16B `RoomId`）、`DiscoveryLimits`（`MaxDatagramBytes=1024`、`MaxResponseBytes=585`）、`LanDiscoveryResponder`（默认端口 47777，一 responder 只服务一房，单播应答 + 0–50ms 随机抖动）、`LanDiscoveryClient`（单飞 + 500ms 限速 + 1s 收集窗口、按 16B `RoomId` 聚合同房多网卡端点）、`RoomCandidate`（`EndPoints` 去重升序 + `Compatible`/`IncompatibleReasonKey`）、`RoomRowModel`、`RoomTexts`。
- 版本门控：解析时比对 `ProtocolVersion.Value`（2）、`RulesVersion.Value`（3）、`ContentCatalog.ContentHash`，不匹配写原因键 `incompatible.protocol`/`incompatible.rules`/`incompatible.content` 且列表行置灰。

## 2. 传输与帧协议（`Mahjong.Core.Protocol` + `Mahjong.Session.Network`）

- Core 零 `System.Net`：`FrameCodec`（`[u32 length][u8 type][payload]`、64KB 上限）、`HandshakeCodec`（`Hello`/`Welcome`/`Reject`/`Resume`）、`SyncBatchCodec`（`0x23 SyncBatch` 四类同步原语编解码）、`SyncEncoder`、`ProtocolMessages`。
- 传输接缝：`ITransport`/`IConnection`/`TcpTransport`/`TcpConnection`；`RoomJoinClient` 按 `RoomCandidate.EndPoints` 的「来源 IP + `candidate.GamePort`」顺序建连（单端点 2s、总 5s，首个 `Welcome` 即定）。

## 3. 宿主、线程与队列（`TcpSessionHost`）

- 单宿主线程 `lan-session-host`（后台、间隔 `1/TickRate`）驱动 `Pump()` 五段：① 排空 `AcceptRequest`/`CloseRequest` 与入站帧（未握手走 `HandshakeProcessor`，已握手走 `CommandIngress`/`PumpResume`/`PumpAck`/`PumpPing`）→ ② `GameSession.Step(Tick + 1)` → ③ `PumpOutbound` 按连接视角从 `SyncStreamHub` 取 `GetRecordsFrom(LastSentSeq + 1)` 经 `BatchAssembler` 组 `0x23 SyncBatch` 下发 → ④ `HeartbeatMonitor`（5s Ping、15s 判死）→ ⑤ `PumpLobby`（应用待改设置、5s 握手/重连超时、目录对账、终局转 `Closed` 关全部连接）。
- 宿主会话装配经 `NetworkSessionFactory`（默认 `ISessionHostFactory`），为大厅真人座装配 `RemotePlayerProxy`、其余座装配 `BotPlayerProxy`。
- 每连接一读一写任务：入站有界 `Channel` 256（`Wait` 背压），出站有界 64（`TryWrite`，满即投 `CloseRequest`）；连接表与 `NextConnectionId` 只由宿主线程写，单连接关闭唯一归口 `CloseConnection`。
- 大厅态 `LobbyState`（`Waiting`/`Playing`/`Closed`）：verb 6 `Start`（房主）与 verb 7 `Ready`（4 座全就绪自动开局）不进 `GameSession.Submit`；经 `Sync kind 4`（5B `LobbyStatePayload`）下发。

## 4. 重连、托管与幂等

- 座位状态 `SeatState`（`Online=0`/`Grace=1`/`Bot=2`/`Offline=3`）归 `GameSession`，连接与 32B `playerToken` 原文归 `SeatDirectory`（`CryptographicOperations.FixedTimeEquals`）。
- 断线四步：先关 `IConnection`，再调 `SetSeatOffline(seat, GraceTicks)`（默认 300 tick = 30s），在 `SyncStreamHub` 发布 `SeatControl(SeatState, Grace)` 并广播 `Sync kind 2(1)`，保留座位与流。
- `GameSession.Step` 最前扫描 `Grace` 到期（跳过 `ReconnectPending`）→ `TakeoverByBot` → 发布 `SeatControl(SeatState, Bot)` + `Sync kind 2(2)`；重连 `Hello(token≠0)` 挂起 `ReconnectPending`、踢旧连接（旧断开不产 Grace）、不发二次 `Welcome`；`Resume` 下发带外 `UiAttachMode(Detached)`（`seqBase = 0`）→ 从该座视角流 `seq = 1` 全量补发 `SyncBatch` 至 `snapshotLastSeq` → 下发带外 `UiAttachMode(Attached)` → `ResumeSeat`（切回 `RemotePlayerProxy` 并重置当前未决决策 deadline）→ 权威 `Sync kind 2(0)` → 实时 `SyncBatch`；客户端镜像追帧结束自然停在与权威同一决策点，无额外询问包。
- `NetworkSessionAdapter`：每座 256 容量 FIFO `(seat, requestId)` 幂等桶（断线不清、终局/`Offline` 清桶）、不随重连清零的单调 `clientSeq` 校验、托管与终态拦截；客户端退避工具 `ReconnectBackoff`（1s→2s→4s→8s，30s 窗口）。

## 5. 观战（`SpectatorDirectory`）

- 无座位连接，上限由 `TcpSessionHostOptions.SpectatorLimit`（0–254，默认 8）决定，`Id` 从 1 单调不复用，与 4 座独立计数；满员回 `Reject(reason=7)`。
- 身份盲观战取 `SyncStreamHub.ForSpectator()`（隐藏四家暗手牌 `CardReveal`，仅广播公开揭示、标量、裁决与座位状态）；私有房 Waiting 期可经 `TryUpdateLobbySettings` 开全知取 `ForPanorama()`（255 流，含四家暗手牌揭示）。
- 局中观战 `Welcome` 后先发带外 `UiAttachMode(Detached)`，从 `seq = 1` 全量补发本视角流 `SyncBatch`，再发 `UiAttachMode(Attached)` 并补 `Sync kind 4`；上行仅许 `Ping`/`Ack`，其余帧直接断开并记端点与原因，不 `Submit`、不回 `Reject`。

## 6. 日志标记

| 标记 | 触发点 | 通道 |
|---|---|---|
| `LAN HOST READY port=<p>` | `Bind` + `Start` 成功后（每进程恰一行） | stdout |
| `LAN JOINED seat=<n>` | 收到 `Welcome` 后（观战 `<n>=255`） | stdout |
| `LAN GRACE seat=<n>` | 座位进入 `SeatState.Grace` 时 | stdout |
| `LAN BOT TAKEOVER seat=<n>` | 300 tick 宽限到期 `TakeoverByBot` 后 | stdout |
