# 局域网联机操作手册

> 涵盖开房、加入、观战、两房并行与断网重连的 UI 路径、开发命令行快捷方式、期望日志标记与退出码。协议细节见 [protocol.md](../specs/protocol.md)，架构与类型见 [network.md](../subsystems/network.md)。

## 1. 房主开房

- **产品 UI 路径**：普通启动客户端 → 主界面点「局域网游玩」→ 房间列表点「创建房间」→ 填房间名/6 位房间码/游戏端口（默认 `5001`）/发现端口（默认 `47777`）→ 点「创建」进入房主窗口（`UI/LanHost.tscn`），房主自动占 `seat=0` 后点「开始对局」。
- **开发命令行快捷方式**：

```powershell
Mahjong.exe --host --room ABCDEF --discovery-port 47777 --game-port 5001
```

- **期望标记（stdout）**：恰 1 行 `LAN HOST READY port=5001`，随后自加入 1 行 `LAN JOINED seat=0`。
- **退出码**：`0` 正常退出；`1` 参数缺值/越界/互斥、游戏端口或发现端口被占用（`DiscoveryStartError.PortInUse`）、自加入失败。

## 2. 客户端发现与加入

- **产品 UI 路径**：普通启动客户端 → 主界面点「局域网游玩」→ 房间列表自动刷新发现同网段房间（或手动输入 IP 与端口）→ 点行内「加入」→ 等待房主开局或 4 座全 Ready 自动开局。
- **开发命令行快捷方式**：

```powershell
Mahjong.exe --join 192.168.1.10 --game-port 5001
```

- **期望标记（stdout）**：`LAN JOINED seat=1`（按接入序取 `1`–`3`）。
- **退出码**：`0` 正常退出；`1` 缺 `--game-port`/端口不在 1–65535/与 `--host`/`--spectate` 互斥。

## 3. 观战（身份盲与全知）

- **产品 UI 路径**：普通启动客户端 → 主界面点「局域网游玩」→ 房间列表点行内「观战」；私有房房主可在开局前在 `UI/LanHost.tscn` 勾选「全知观战」（开局后只读锁定）。
- **开发命令行快捷方式**：

```powershell
Mahjong.exe --spectate 192.168.1.10 --game-port 5001
```

- **期望标记（stdout）**：`LAN JOINED seat=255`；观战只读，满员（默认 8）回 `Reject(reason=7)`。
- **退出码**：`0` 正常退出；`1` 参数缺值/越界/互斥。

## 4. 两房并行隔离

在同一局域网或两台机器上同时开两房，需使用不同房间码、不同发现端口与不同游戏端口：

```powershell
# A 房
Mahjong.exe --host --room ABCDEF --discovery-port 47777 --game-port 5001
# B 房
Mahjong.exe --host --room UVWXYZ --discovery-port 47778 --game-port 5002
```

- **期望标记（stdout）**：两房各输出 1 行 `LAN HOST READY port=5001` / `LAN HOST READY port=5002`；用 A 房房间码直连 B 房端口被 `Reject(reason=6)` 拒绝；两房 tick、事件流、计分与托管互不影响。
- **退出码**：端口冲突时后启动进程退出 `1`。

## 5. 断网、托管与重连

- **断网触发**：对局中某玩家断网（或 15s 无有效帧心跳超时），房主关闭其连接并置 `Grace`（300 tick = 30s）；30s 到期自动由 Bot 接管。
- **重连恢复**：使用 `Welcome` 下发的 32 字节 `playerToken` 发起 `Hello(token)` → `Welcome` → `Resume(token, lastAckSeq)`，服务端从 `seq=1` 全量重放并立即交还座位、重置当前未结算请求超时。
- **期望标记（stdout）**：断线输出 `LAN GRACE seat=<n>`；300 tick 到期输出 `LAN BOT TAKEOVER seat=<n>`；重连成功再输出 `LAN JOINED seat=<n>`。
- **退出码**：`0` 正常。
