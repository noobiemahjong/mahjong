# Agent Note: 公网单端口 WebSocket（ws/wss）传输

Status: implemented — 在既有 `IConnection` 接缝上新增 `WebSocketConnection` 与服务端 `/ws` 端点，使公网 HTTP API 与游戏流量共享单端口

## Problem

既有公网宿主需要同时暴露 HTTP Minimal API（默认 `8080`）与裸 TCP 游戏端口（默认 `9000`），无法直接运行在只暴露单个 HTTP/HTTPS 端口且自动终结 TLS 的平台与反代上（如 Tailscale Funnel、Hugging Face Spaces、Cloudflare Tunnel 与单端口 Nginx/Caddy）。

既有决策 [v1 网络传输](2026-10-28-network-transport.md) 已将传输抽象为 `IConnection` 接缝，并明确未来需要 WebSocket 时只换实现、不改协议与上层。

## Decision

1. **复用帧格式**：每条二进制 WebSocket 消息恰好承载一整帧 `[u32 length][u8 type][payload]`，`FrameCodec` / `HandshakeCodec` / `SyncBatchCodec` 保持不变。
2. **纯 BCL 实现**：在 `Mahjong.Session.Network` 新增 `WebSocketConnection : IConnection` 与 `WebSocketClientTransport`（基于 `System.Net.WebSockets.ClientWebSocket`，兼容 NativeAOT，零新增依赖）；`Close` 使用 `Abort` + `Dispose`，不在宿主单泵线程阻塞等待关闭握手。
3. **保留域名用于 TLS SNI**：`RoomCandidate` 新增可选 `WebSocketUri`；客户端 `PublicRoom` 在响应携带有效 `wsUrl` 时跳过 IP 预解析，直接经 `ClientWebSocket.ConnectAsync(Uri)` 连接（并在反代漏传 `X-Forwarded-Proto` 且与当前 HTTPS 控制面同主机默认端口时自动升级为 `wss`）；`LanGame` 重连复用同一 `RoomCandidate`。
4. **服务端单端口合流**：`MultiRoomTcpHost` 新增 `StartWithoutTcp()` 与 `AcceptExternalConnection(IConnection)` 复用既有首帧 `Hello` 版本校验与房间码路由；`ServerWebApp` 新增 `GET /ws`（处理函数等待 `ClosedTask` 保持连接存活），并在 `POST /rooms`、`POST /rooms/{code}/join`、`GET /rooms/{code}` 中返回可选 `wsUrl`（支持 `MAHJONG_PUBLIC_WS_URL` 覆盖与 `X-Forwarded-Proto` 推导）。
5. **兼容裸 TCP 与 PaaS 环境变量**：`MAHJONG_TCP_PORT=0` 启用纯 HTTP+WS 单端口模式；`MAHJONG_HTTP_PORT` 未设时回退标准 `PORT` 环境变量；局域网 `--host` 与无 `wsUrl` 的旧公网服务器继续走 `TcpTransport`。

## Alternatives considered

- **强制所有连接改走 WebSocket（移除裸 TCP）**：局域网 `--host` 与既有直连工具无 HTTP 服务，强改会破坏现有局域网模式与测试。
- **TLS 裸 TCP 直通（SNI）**：无法兼容只支持 HTTP/WS 升级的 Hugging Face Spaces 与标准 HTTP 反代，且需要客户端额外处理证书/SNI 配置。
- **引入第三方 WebSocket 库**：`System.Net.WebSockets` 已内置于 .NET 10 BCL 且兼容 NativeAOT，不需要增加依赖与 trimmer 验证面。

## Consequences

- `Mahjong.Server` 可在单端口下同时承载 HTTP API 与 `ws://`/`wss://` 对局流量，直接兼容 Tailscale Funnel、Hugging Face Spaces 与 Nginx/Caddy 单端口反代。
- 未携带 `wsUrl` 的旧服务器与局域网模式行为不变；协议版本、规则版本与 `.mjr` 格式不变。
- `ServerWebApp` 需在 `/ws` 中等待 `ClosedTask`，避免 Kestrel 在升级处理器返回时提前中止连接。
