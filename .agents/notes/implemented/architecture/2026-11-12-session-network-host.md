# Agent Note: 传输与宿主落在 Session.Network：接受路径与取号按单源约束

Status: implemented — TCP 传输/宿主落 `Mahjong.Session.Network`、帧编解码落 `Mahjong.Core.Protocol`；接受用 `Poll` 轮询、连接号单源分配、私有化在流层、两网络事件不进回放 Body。

## Problem

T-2 要把一个房主内嵌权威会话接到局域网上，落点、时钟、取号与关闭归口必须一次定死：任一处理解成「各单元各写一份」，就会出现第二份字节表、第二个连接号来源或第二条关闭路径。三个具体缺陷在实现中被实测出来，决定了最终形状：

1. 中止挂起的 AcceptEx 会漏连接。关闭监听 socket 时，内核把手已握完的连接留在 established，用户态没有句柄可关：裸 `Socket.AcceptAsync(SAEA)` 接受循环 10/20 轮各漏 1 条，`AcceptTcpClientAsync(token)` 14/20 轮各漏 1 条，且发生在 `Stop` 与并发 connect 竞争时，宿主日志 0 行（该连接从未进入 `IConnection`）。
2. 连接号若有第二个来源，「`NextConnectionId` 是下一个将分配的号」就无法被脚本或测试判死，T-4 的观战槽 `Id` 单调性也会跟着漂。
3. `0x1B Reveal`/`0x1C HandCount` 是网络专有事件（M1 T-1 §2 记「回放 type = —」）；若录制器照收，新录制的 `.mjr` Body 会带上这两类子帧，回放面与本地对局分叉。

## Decision

1. **落点**（D-M2-02）：传输/宿主/握手/大厅/座位与观战目录/加入客户端在 `Mahjong.Session.Network`；十类帧的编解码在 `Mahjong.Core.Protocol`，Core 保持零 `System.Net`（`CoreAssemblyDependencyTests` 守护）。程序集边界只开两行 `InternalsVisibleTo`：`Mahjong.Tests` 与 `Mahjong.Client`；后者仅授权 Client 复用 `HeartbeatMonitor` 的 5s/15s 语义（Client 是第一方宿主 UI，LAN 房主即其内嵌），不得再扩（CR-M2T2-29）。
2. **时钟**（D-M2-03）：`TimeProvider` 只供心跳、握手超时与 `Pump` 间隔；`GameSession` 与 Core 不读时钟。客户端单端点 2s 预算用 `CancellationTokenSource.CancelAfter` 的真实计时器，与发现层的 1s 收集窗口同口径。
3. **Pump 五段**（`TcpSessionHost` 为 `sealed partial`，分段追加不重叠）：① 排空 `AcceptRequest`/`CloseRequest` 与逐连接入站帧（未握手走 `PumpHandshake`、已握手走 `PumpIngress`）→ ② `StepSession` → ③ 逐连接 `PumpOutbound`（选流 → `Drain` → 组 `Batch`）→ ④ `PumpHeartbeat`（Ping 5s、15s 判死）→ ⑤ `PumpLobby`（设置应用、握手超时、目录对账、`GameEnded` 关房）。会话只在宿主线程推进；读/写任务只投请求，关闭唯一归口是 `CloseConnection`。
4. **接受路径**：`TcpTransport.AcceptAsync` 用 `Socket.Poll(15ms)` + 同步 `Accept` 轮询，监听 socket 上不挂 AcceptEx；关闭时内核复位排队连接，回环 20 轮 0 泄漏。取消粒度 ≤15ms，已排队连接零额外延迟，只阻塞宿主的接受线程。
5. **连接号单源**（D-M2-43、CR-M2T2-10）：`AllocateConnectionId` 在 `AcceptConnection` 内以 `Interlocked.Increment - 1` 取号（首个 1、单调），`NextConnectionId` 返回「下一个将分配的号」；`SeatDirectory`/`SpectatorDirectory` 只记录，观战 `Id` 由目录各自 1 起单调分配。
6. **帧级私有化**（D-M2-12/D-M2-42、CR-M2T2-14）：`RequestOpened` 的可见性在流层判定 —— `VisibilityPolicy.CanSeeRequestOpened` + `SessionStream` 编码前整帧跳过，目标座位与全景各得一条、身份盲观战与其他座位无帧；`RequestClosed` 与其余事件公开。宿主不承担「丢别人的 0x15」，避免同一条规则两处实现。
7. **录制面**（CR-M2T2-20）：`ReplayRecorder` 跳过 `Batch`/`HandSync`/`Reveal`/`HandCount`；`ReplayValidation` 的顶层上界与子帧量长仍认两类型，旧 `.mjr` 里已含这两类子帧时可读。写入器层不设白名单（将来若出现绕过录制器的路径，需先把「可入回放种类」收敛成单一白名单）。

## Alternatives considered

- **保留 `AcceptTcpClientAsync(token)`**：代码最短，但 `Stop` 与并发 connect 竞争时按 14/20 概率漏一条 established 连接，且无法在用户态回收。改后仍有 15ms 的取消粒度代价，对回合制可接受。
- **裸 `Socket.AcceptAsync(SAEA)`**：仍挂 AcceptEx，10/20 轮漏连；`AcceptSocket` 在错误完成时恒 null，等于没有补救点。
- **在宿主 `Pump` 里丢弃非目标座 `0x15` 做私有化**：连接选流已决定「看到哪些帧」，再在宿主按事件判一次就有两份可见性规则；T-4 的观战档会跟着分叉。
- **连接号由目录/握手各自取**：`NextConnectionId` 失去单源语义，观战 `Id` 与连接号会互相污染。
- **把 `0x1B`/`0x1C` 录进 Body**：回放面会多出本地对局不存在的事件，M1 的「回放 type = —」两行失效；若必须可回放，应改回放格式版本而不是偷偷录。
- **`ITransport`/`IConnection` 上用 Godot 传输**：服务端无法复用，协议码不能共享（[v1 网络传输](2026-10-28-network-transport.md) 已否决）。

## Consequences

- 一处字节表：`Core.Protocol` 的 `FrameTypes`/`RejectReasons`/`SyncKinds` 是唯一常量来源，宿主与客户端都取它；Welcome 六键的键表只在 `HandshakeSettings.ToWelcomeSettings`。
- 关闭语义：读/写任务与握手/大厅只投 `CloseRequest`，`CloseConnection` 串行「注销 → 完读 → 排空出站 → 等写 ≤1s → join 读 → `Close`」，4 条连接同拍断开会阻塞宿主线程至多数秒，这是回环用例 15s 读超时的来源之一。
- 守卫面：`Network/` 豁免 `TimeProvider` 与网络/线程/锁/IO token，逻辑文件零豁免；`TimeProvider` 必须成对改 `ForbiddenSourceTokens` 与 `NetworkExemptSourceTokens`（只改一侧等于空操作或误杀发现层）。
- 程序集边界：Session 的 internal 面只对 `Mahjong.Tests` 与 `Mahjong.Client` 两行；新增 internal 消费者须先报 CR（默认不放行），否则 internal 面会退化成公开 API 的捷径。
- 文档落点：宿主与协议的事实归 [architecture](../../../../docs/architecture.md) 与 [protocol](../../../../docs/specs/protocol.md)；本页只留为什么这么定与放弃了什么。
