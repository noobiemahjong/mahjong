# 公网服务器部署与运维手册

> 覆盖 Docker 构建、运行、环境变量、防火墙、`curl` 冒烟与排障。架构与组件职责见 [subsystems/server.md](../subsystems/server.md)。

## 1. 预构建产物运行

- **Docker（GHCR 多架构镜像，支持 `linux/amd64` 与 `linux/arm64`）**：

```sh
docker pull ghcr.io/noobiemahjong/mahjong-server:latest
docker run -d --name mahjong-server \
  -p 8080:8080 -p 9000:9000 \
  -v mahjong-replays:/app/replays \
  -e MAHJONG_PUBLIC_HOST=your.domain.or.ip \
  -e MAHJONG_PUBLIC_TCP_PORT=9000 \
  ghcr.io/noobiemahjong/mahjong-server:latest
```

- **Windows 独立服务端**：从 [GitHub Releases](https://github.com/noobiemahjong/mahjong/releases) 下载 `Mahjong-<tag>-server-win-x64.zip`（自包含单文件，无需预装 .NET 运行时），解压后运行 `start-server.bat` 或执行 `Mahjong.Server.exe --serve`。

## 2. 从源码构建 Docker 镜像

```sh
docker build -t mahjong-server .
docker run -d --name mahjong-server \
  -p 8080:8080 -p 9000:9000 \
  -v mahjong-replays:/app/replays \
  -e MAHJONG_PUBLIC_HOST=your.domain.or.ip \
  -e MAHJONG_PUBLIC_TCP_PORT=9000 \
  mahjong-server
```

- 镜像基于多阶段构建（`sdk:10.0` → `aspnet:10.0`），仅打包服务端程序集与 `content/*.json`、`content/tables/`。
- VPS 防火墙需放行 `8080/tcp`（HTTP API，建议前置 Nginx/Caddy 做 HTTPS 反代）与 `9000/tcp`（游戏协议）。

## 3. 环境变量

| 变量 | 默认值 | 说明 |
|---|---|---|
| `MAHJONG_CONTENT_DIR` | `/app/content` | 内容与查表目录 |
| `MAHJONG_REPLAY_DIR` | `/app/replays` | `.mjr` 与 `manifest.json` 持久化目录 |
| `MAHJONG_REPLAY_RETENTION` | `30` | 最大保留局数（1–500），超出淘汰最旧 |
| `MAHJONG_HTTP_PORT` | `PORT` 或 `8080` | HTTP Minimal API 与 `/ws` 监听端口 |
| `MAHJONG_TCP_PORT` | `9000` | 单端口多房间 TCP 监听端口；设为 `0` 关闭裸 TCP（纯 WS 单端口模式） |
| `MAHJONG_PUBLIC_HOST` | 请求 Host | 对外返回给客户端的游戏服地址 |
| `MAHJONG_PUBLIC_TCP_PORT` | 监听端口 | 对外返回给客户端的游戏服 TCP 端口 |
| `MAHJONG_PUBLIC_WS_URL` | 自动推导 | 对外返回的游戏 WebSocket URL（如 `wss://your.domain/ws`），留空按 `X-Forwarded-Proto` 推导 |
| `MAHJONG_MAX_ROOMS` | `64` | 并发活动房间上限（1–1024） |
| `MAHJONG_LOG_LEVEL` | `info` | JSON Lines 最低级别（`debug`/`info`/`warn`/`error`） |

## 4. 单端口 WSS 部署（Tailscale Funnel / HF Spaces / 反代）

- **Tailscale Funnel**：服务端以 `MAHJONG_HTTP_PORT=8080 MAHJONG_TCP_PORT=0` 启动后执行 `tailscale funnel --bg 8080`（可配 `MAHJONG_PUBLIC_WS_URL=wss://<node>.<tailnet>.ts.net/ws`）。
- **Hugging Face Spaces（Docker）**：设置 `MAHJONG_HTTP_PORT=7860`（或依赖平台 `PORT`）与 `MAHJONG_TCP_PORT=0`，客户端填写 `https://<space>.hf.space` 即可经 `wss://<space>.hf.space/ws` 对局。
- **Nginx/Caddy 反代**：转发 HTTP 与 `/ws`（Nginx 需 `proxy_http_version 1.1`、`Upgrade`/`Connection` 与 `X-Forwarded-Proto https`）。

## 5. 冒烟验证（`curl`）

```sh
curl -s http://127.0.0.1:8080/healthz
curl -s -X POST http://127.0.0.1:8080/rooms -H "Content-Type: application/json" -d '{"name":"smoke","maxPlayers":4}'
curl -s "http://127.0.0.1:8080/rooms"
curl -s "http://127.0.0.1:8080/replays?limit=30"
```

## 6. 排障

- 查看日志：`docker logs -f mahjong-server`（stderr 单行 JSON Lines，含 `room` 与 `event`）。
- 若客户端被 `Reject(0/1/2)` 拒绝，比对 `/rooms` 建房响应的 `protocolVersion`、`rulesVersion`、`contentHashHex` 与客户端版本。
- 若下载回放返回 `500`，检查对应 `.mjr` 文件是否损坏或被外部修改（`FileReplayStore` 会记录 `sha256 mismatch`）。
- 服务器重启不会丢失已落盘回放；挂载卷 `/app/replays` 即可跨容器升级保留。
