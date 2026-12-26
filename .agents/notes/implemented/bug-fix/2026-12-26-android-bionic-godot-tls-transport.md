# Agent Note: Android linux-bionic HTTPS/WSS 改走 Godot mbedTLS

Status: implemented — Android 端将 `PublicServerClient` 与 WebSocket 建连路由到 `Godot.HttpClient` / `Godot.WebSocketPeer`，避开 `linux-bionic-arm64` 下 .NET OpenSSL 原生崩溃

## Problem

Android 导出启用了 `dotnet/android_use_linux_bionic=true`（.NET 10 `linux-bionic-arm64` NativeAOT）。在该运行时下，.NET 的 `SocketsHttpHandler` / `SslStream` 调用 Linux OpenSSL 互操作（`libssl.so`），与 Android 系统的 BoringSSL 存在 ABI/加载冲突，导致手机和平板在进入主界面执行首次 `https://` 探活（`PublicServerClient.CheckHealthAsync`）时直接闪退；桌面 Windows 使用 SChannel 不受影响。

## Decision

1. **按平台切换 TLS 后端**：新增 `ClientWebSocketConnector.UseGodotTls`（同时检查 `OperatingSystem.IsAndroid() || OS.HasFeature("android")`，防止 `linux-bionic-arm64` 下 `OperatingSystem.IsAndroid()` 返回 false）。
2. **Android WebSocket**：新增 `GodotWebSocketConnection : IConnection` 封装 `Godot.WebSocketPeer`（`TlsOptions.Client()`、256KB 收发缓冲、4096 包队列应对追帧、20s 心跳、`lock (_gate)` 串行化访问），并在 `NetworkLobby` 与 `LanGame` 中传给 `RoomJoinClient`。
3. **Android HTTP/HTTPS**：`PublicServerClient` 在 `UseGodotTls` 为真时通过每次新建的 `Godot.HttpClient` + `TlsOptions.Client()` 发请求与轮询响应，桌面端继续保留 `System.Net.Http.HttpClient`。
4. **探活兜底**：`CheckHealthAsync` 对意外托管异常记日志并返回不可达，避免主界面探活击穿应用。

## Alternatives considered

- **在 APK 中自行打包静态 OpenSSL**：放弃，显著增大 APK 体积并引入额外 C 原生库维护与安全更新成本。
- **桌面端也强制切换为 `Godot.HttpClient` / `WebSocketPeer`**：放弃，桌面端 .NET BCL 网络栈已在单测与真实运行中稳定验证，且无轮询开销。
- **关闭 TLS 校验或降级明文 HTTP**：放弃，Cloudflare Tunnel / Tailscale Funnel 等公网入口均要求 HTTPS/WSS。

## Consequences

- Android 真机与平板在访问 `https://` 与 `wss://` 公网服务器时使用 Godot 内置 mbedTLS 与系统 CA，绕开 .NET Linux OpenSSL 崩溃。
- 协议格式与桌面端行为不变，仅 Android 侧 WebSocket 与 HTTP 增加 2–5ms 异步轮询。
- 后续仍需在真机安装新打包的 APK 实测主界面探活与 WSS 对局连通性。
