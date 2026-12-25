# Server 子系统（公网无头服务器）

> 落点：`src/Mahjong.Server/`（`Program.cs`、`Http/`、`Replay/`、`Logging/`）与 `src/Mahjong.Session/Network/Server/`。部署与运维命令见 [cookbook/server.md](../cookbook/server.md)，协议契约见 [specs/protocol.md](../specs/protocol.md)。

## 1. 启动模式（`Program.cs`）

- 无参数：打印 `M0.1 SERVER OK` 后返回 0。
- `--host`：局域网单房模式，复用 `TcpSessionHost` 与 `LanDiscoveryResponder`。
- `--serve`：公网多房间模式，装配 `FileReplayStore`、`RoomManager`、`MultiRoomTcpHost`、`ServerWebApp` 与 `JsonLineLogger`。

## 2. 多房间与单端口路由（`Mahjong.Session.Network`）

- `RoomCodeGenerator`：6 位大写房间码（排除 `0/O/1/I`），大小写不敏感规范化。
- `RoomManager`：维护房间码表与生命周期 `Created(60s 宽限) → Waiting(600s 空置回收) → Playing(全真人离线立即销毁 D13) → Closed`；支持 D29 `MatchRules`、码冲突重试 5 次、`hostToken` 开局鉴权、Waiting 期房主顺延与终局回房连开。
- `MultiRoomTcpHost`：单监听端口（默认 9000），预读首帧 `Hello` 校验版本三元组（不匹配回 `Reject(0/1/2)`）后按 `roomCode` 路由至对应房间 `TcpSessionHost`（未找到回 `Reject(6)`），由单泵线程 `server-session-host` 推进 `PumpAll()`。

## 3. HTTP Minimal API（`Mahjong.Server.Http`）

- 端口默认 8080，请求体上限 8KB（超限 `400`），同 IP 建房限流 1 次/秒（超限 `429`）。
- 房间端点：`POST /rooms`、`POST /rooms/{code}/start`、`POST /rooms/{code}/join`、`GET /rooms`（`?state=`）、`GET /rooms/{code}`。
- 回放与探活：`GET /replays`（`?limit=30&roomCode=`）、`POST /replays/{id}/token`、`GET /replays/{id}?token=`（`Range` 206、全量一次性消费、损坏 `500`）、`GET /healthz`。
- 对外地址优先取 `MAHJONG_PUBLIC_HOST` / `MAHJONG_PUBLIC_TCP_PORT`，未配时回退请求 Host 与运行中 TCP 端口。

## 4. 回放仓库（`Mahjong.Server.Replay`）

- `FileReplayStore` 同时实现 `IReplayCatalog` 与 `ISessionReplayHook`：开局创建 `.mjr`（含 D29 规则与 `IsCompleted` 标志），正常终局与中断关房均登记入 `manifest.json`。
- 启动时校验清单、清除悬挂记录与孤儿 `.mjr`/`.tmp`；超出 `MAHJONG_REPLAY_RETENTION`（默认 30）按 `createdAt` 淘汰最旧文件；读取前校验 SHA-256。

## 5. 日志（`Mahjong.Server.Logging`）

- `JsonLineLogger` 线程安全输出单行 JSON Lines 至 stderr（`ts`/`level`/`event`/`room`/`sessionId`/`msg`），按 `MAHJONG_LOG_LEVEL` 过滤，不记录手牌内容。
