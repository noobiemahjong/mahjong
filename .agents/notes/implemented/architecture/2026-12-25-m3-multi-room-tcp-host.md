# Agent Note: M3 单端口多房间 TCP 宿主与房间生命周期

Status: implemented — 以 `MultiRoomTcpHost` + `RoomManager` 复用既有 `TcpSessionHost`，预读首帧 `Hello` 按 `roomCode` 路由

## Problem

M3 公网服务器需要在单个 TCP 游戏端口上托管多个独立房间（各自持有独立 `GameSession`、大厅与观战目录），并支持 6 位大小写不敏感房间码、D29 `MatchRules`、HTTP 开局、创建/空置超时回收、Waiting 期房主离房顺延、D13 全真人离线销毁与终局回房连开，同时不破坏既有局域网单房契约（`protocolVersion = 3`）和 `Mahjong.Session` 的 AOT 安全性。

## Decision

1. **复用 `TcpSessionHost` 作为单房内核**：在 `TcpSessionHost` 上补最小线程安全快照（`LobbySnapshot`/`ConnectedHumanCount`/`ConnectedSpectatorCount`/`IsWaiting`/`IsPlaying`/`IsClosed`）与三个内部控制入口（`EnqueueRoutedConnection`、`RequestStart`、`RequestClose`），子房不调 `Bind`/`Start`，统一由 `MultiRoomTcpHost` 单泵线程 `server-session-host` 调 `RoomManager.PumpAll()` 推进。
2. **预读首帧 `Hello` 路由**：`MultiRoomTcpHost` 接受连接后在轻量异步任务内读取首帧 `Hello`（带 5s 超时），先按协议顺序校验版本三元组（不匹配直接回 `Reject(0/1/2)`），再按大写规范化 `roomCode` 查找活动房间并把 `(connection, frameType, payload)` 投入对应房间的 `HostRequest.AcceptRequest` 预读队列；`AcceptConnection` 在启动 `ReadLoopAsync` 前先写入 `Inbound` 保序，由既有 `PumpHandshake` 完成密码、容量、重连与 `Welcome`。
3. **不改 `Hello` 协议表达房主归属**：首位入座真人自动为房主；新增可选参数 `TcpSessionHostOptions.ReassignHostOnLeave`（LAN 默认 `false`，公网 `RoomManager` 传 `true`），Waiting 期房主离房顺延给最小已加入座位。HTTP `POST /rooms/{code}/start` 另以 32B base64url `hostToken` 鉴权。
4. **终局默认回房连开 + D13 销毁**：`RoomManager` 默认 `ReturnToLobbyOnGameEnd = true`，场终复位回 `Waiting`；对局中 `ConnectedHumanCount == 0` 立即销毁房间、释放房间码并断开观战者；`Created` 60s 无人入座、`Waiting` 600s 空置同样回收。

## Alternatives considered

- **为每个房间分配独立监听端口**：会增加 VPS 防火墙与 Docker 端口映射复杂度，也不符合单端口 9000 的部署模型。
- **重写一套独立多房间会话宿主**：会复制 `TcpSessionHost` 中已验证的握手、重连、幂等、观战与档案广播逻辑，增加分叉风险。
- **在 `Hello` 中新增 `hostToken` 字段**：需要递增 `protocolVersion` 到 4 并破坏局域网兼容性，收益不如“首位入座 + Waiting 顺延 + HTTP 单独鉴权”。

## Consequences

- `protocolVersion` 保持 3，局域网与公网共用同一套 `TcpSessionHost`、`HandshakeProcessor` 与 `LobbyState`。
- `HandshakeProcessor` 对 `RoomNotFound` 改为 `StringComparison.OrdinalIgnoreCase`，与房间码大小写不敏感契约一致。
- 新增 `src/Mahjong.Session/Network/Server/` 全部为纯 C# 且无动态反射，兼容 `Mahjong.Client` 的 NativeAOT 裁剪根。
