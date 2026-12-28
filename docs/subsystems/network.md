# Network 子系统（局域网发现、传输、宿主、重连与观战）

> 落点：`src/Mahjong.Core/Protocol/`、`src/Mahjong.Session/Network/`、`src/Mahjong.Client/Network/`。协议字节格式见 [protocol.md](../specs/protocol.md)，发现报文见 [discovery.md](../specs/discovery.md)。

## 1. 发现（`Mahjong.Session.Network.Discovery`）

- 公开面：`IRoomAdvertisement`（13 属性含 16B `RoomId`）、`DiscoveryLimits`（`MaxDatagramBytes=1024`、`MaxResponseBytes=585`）、`LanDiscoveryResponder`（默认端口 47777，一 responder 只服务一房，单播应答 + 0–50ms 随机抖动）、`LanDiscoveryClient`（单飞 + 500ms 限速 + 1s 收集窗口、按 16B `RoomId` 聚合同房多网卡端点）、`RoomCandidate`（`EndPoints` 去重升序 + `Compatible`/`IncompatibleReasonKey`）、`RoomRowModel`、`RoomTexts`。
- 版本门控：解析时比对 `ProtocolVersion.Value`（5）、`RulesVersion.Value`（7）、`ContentCatalog.ContentHash`，不匹配写原因键 `incompatible.protocol`/`incompatible.rules`/`incompatible.content` 且列表行置灰。

## 2. 传输与帧协议（`Mahjong.Core.Protocol` + `Mahjong.Session.Network`）

- Core 零 `System.Net`：`FrameCodec`（`[u32 length][u8 type][payload]`、64KB 上限）、`HandshakeCodec`（`Hello`/`Welcome`/`Reject`/`Resume`；`Hello` 含 `voiceGender u8`）、`SeatProfilesCodec`（`Sync kind 5` 四座档案）、`SyncBatchCodec`（`0x23 SyncBatch` 四类同步原语编解码）、`SyncEncoder`、`ProtocolMessages`。
- 传输接缝：`ITransport`/`IConnection`/`TcpTransport`/`TcpConnection`/`WebSocketConnection`/`WebSocketClientTransport`（二进制消息一对一承载整帧，`Close` 用 `Abort`+`Dispose`）；`RoomJoinClient` 在 `RoomCandidate.WebSocketUri` 非空时直接经 `WebSocketClientTransport` 建连（保留域名供 TLS SNI），否则按 `RoomCandidate.EndPoints` 的「来源 IP + `candidate.GamePort`」顺序建连（单端点 2s、总 5s，首个 `Welcome` 即定；支持携带 `PlayerToken` 重连，握手期收到 `Sync kind 4 (Closed)` 立即返回 `room-closed`）。

## 3. 宿主、线程与队列（`TcpSessionHost`）

- 单宿主线程 `lan-session-host`（后台、间隔 `1/TickRate`）驱动 `Pump()` 五段：① 排空 `AcceptRequest`/`CloseRequest` 与入站帧（未握手走 `HandshakeProcessor`，已握手走 `CommandIngress`/`PumpResume`/`PumpAck`/`PumpPing`）→ ② `GameSession.Step(Tick + 1)` → ③ `PumpOutbound` 按连接视角从 `SyncStreamHub` 取 `GetRecordsFrom(LastSentSeq + 1)` 经 `BatchAssembler` 组 `0x23 SyncBatch` 下发 → ④ `HeartbeatMonitor`（5s Ping、15s 判死）→ ⑤ `PumpLobby`（应用待改设置、5s 握手/重连超时、目录对账、终局转 `Closed` 关全部连接）。
- 宿主会话装配经 `NetworkSessionFactory`（默认 `ISessionHostFactory`），为大厅真人座装配 `RemotePlayerProxy`、其余座装配 `BotPlayerProxy`。
- 每连接一读一写任务：入站有界 `Channel` 256（`Wait` 背压），出站有界 64（`TryWrite`，满即投 `CloseRequest`）；连接表与 `NextConnectionId` 只由宿主线程写，单连接关闭唯一归口 `CloseConnection`。
- 大厅态 `LobbyState`（`Waiting`/`Playing`/`Closed`）：verb 6 `Start`（房主，他人结算中时拒开）与 verb 7 `Ready`（`slot=0` 准备、`1` 取消、`3` 返回房间清结算位；4 座全就绪且无结算中自动开局）不进 `GameSession.Submit`；经 `Sync kind 4`（6B `LobbyStatePayload`，含 `settlingMask`）下发。
- 局间结算态：`GameSession` 在 `AskRoundContinue` 变化时经 `RoundContinueStateChanged` 触发 `Sync kind 6`（2B `pendingMask`/`readyMask`）广播全房间（含观战），重连/中途观战追帧后补发。
- 四座档案 `Sync kind 5`（`SeatProfilesCodec`）：在入座、离座、重连、观战加入与开局时下发 `(occupied, isBot, avatarId, voiceGender, name)`；开局时宿主为 Bot 随机分配不重复头像与语音性别（`Name` 留空由客户端回退相对方位名）。大厅、牌桌、结算与语音播放统一消费该档案。
- 终局回房：`TcpSessionHostOptions.ReturnToLobbyOnGameEnd = true` 时终局保留在线连接并调 `ResetToWaiting(markSeatedAsSettling: true)` 标结算中（离线座离座清位）；客户端经 `NetworkLobby.Adopt` 回房并上报 `Ready(slot=3)` 清位。

## 4. 重连、托管与幂等

- 座位状态 `SeatState`（`Online=0`/`Grace=1`/`Bot=2`/`Offline=3`）归 `GameSession`，连接与 32B `playerToken` 原文归 `SeatDirectory`（`CryptographicOperations.FixedTimeEquals`）。
- 断线四步：先关 `IConnection`，再调 `SetSeatOffline(seat, GraceTicks)`（`SessionConfig` 默认 300 tick，联机宿主 20Hz 默认 600 tick，均为 30s），在 `SyncStreamHub` 发布 `SeatControl(SeatState, Grace)` 并广播 `Sync kind 2(1)`，保留座位与流。
- `GameSession.Step` 最前扫描 `Grace` 到期（跳过 `ReconnectPending`）→ `TakeoverByBot` → 发布 `SeatControl(SeatState, Bot)` + `Sync kind 2(2)`；重连 `Hello(token≠0)` 挂起 `ReconnectPending`、踢旧连接（旧断开不产 Grace）、不发二次 `Welcome`；`Resume` 下发带外 `UiAttachMode(Detached)`（`seqBase = 0`）→ 从该座视角流 `seq = 1` 全量补发 `SyncBatch` 至 `snapshotLastSeq` → 下发带外 `UiAttachMode(Attached)` → `ResumeSeat`（切回 `RemotePlayerProxy` 并重置当前未决决策 deadline）→ 权威 `Sync kind 2(0)` → 实时 `SyncBatch`；客户端镜像追帧结束自然停在与权威同一决策点，无额外询问包。
- `NetworkSessionAdapter`：每座 256 容量 FIFO `(seat, requestId)` 幂等桶（断线不清、终局/`Offline` 清桶）、不随重连清零的单调 `clientSeq` 校验、托管与终态拦截；客户端退避工具 `ReconnectBackoff`（1s→2s→4s→8s，30s 窗口）。
- 客户端断线自愈（`LanGame`）：同进程内玩家、观战者与 `Desync` 统一走 `ReconnectBackoff` 自动重连（30s 超时后显示「重试连接」+「返回大厅」，收到 `room-closed` 或 `Reject` 立即停试并提示原因）；重连以 `initialClientSeq = Math.Max(1, prevLastClientSeq)` 启用 4096 批重放缓冲，先 `Start()` 再发 `Resume` 并重建镜像追帧。切回前台时若仍在重连则跳过退避立即重试，若看似在线则发 `Ping` 并在 3s 无任何入站帧时判定断线重连；对局期间开启屏幕常亮（退出恢复）。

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
| `LAN BOT TAKEOVER seat=<n>` | 30s 宽限到期 `TakeoverByBot` 后 | stdout |
