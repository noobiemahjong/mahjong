# T-5：局域网客机镜像与 UI 统一（删除 `EventViewCore` / `LiveView`）

状态：见任务表
依赖：[T-4](T-4-单机接入与协议重构.md)
对应 master：[M2.6](../M2.6-同构架构重构.md)
验收：L1（`dotnet build Mahjong.sln -warnaserror`、`dotnet test Mahjong.sln` 0 失败）+ Godot 双进程/四进程 LAN 实测（含重连/托管/观战）；C1–C9 全过。

## 1. 目标

重构 `LanConnection` 与 `LanGame`，让局域网客机与观战直接运行同构 `GameSession`（Mirror 模式），与单机共享同一套 `TableViewProjection`、`TenpaiHintBuilder` 与 `IPresentationSink`，并彻底删除 `EventViewCore` 与 `LiveView`。

## 2. 客机通道与连接层（`LanConnection` → `NetworkSyncChannel`）

- **`LanConnection.cs`**：
  - 读循环解码 `FrameTypes.SyncBatch` 为 `SyncRecord` 序列并入队至线程安全有界队列（保留交接容量、实时容量、溢出置 `NeedsResync` 并以 `DesyncReason` 断线、坏帧以 `ProtocolErrorReason` 断线以及 5s/15s 心跳）。
  - 去除基于旧 `StreamFrame` 字节表和 `VisibilityPolicy` 定长反推的逻辑；`SyncRecord` 自身带清晰结构，解码器不依赖流视角猜测长度。
- **`NetworkSyncChannel`**（实现 `ISyncChannel`）：
  - 在主线程从 `LanConnection` 排空 `SyncBatch`，严格校验 `Seq` 连续性（允许前向跳号——即他座被流层过滤掉的私有 `CardReveal` 导致的批基跳号，照常推进并累计 `SkippedSeqGapCount`；整批已应用则幂等丢弃；应用完一整批后回调 `LanConnection.SendAck(lastSeq)`）。
  - 把有效 `SyncRecord` 喂入通道消费队列供镜像 `GameSession` 读取。

## 3. `LanGame` 同构运行循环与追帧

`LanGame.cs` 的 `_Ready` / `_Process` 重写为镜像同构宿主：

1. **初始化**：构造镜像模式同构 `GameSession`（`SessionConfig` 按 `Welcome.SelfSeat` 装配：`SelfSeat` 0–3 时注入 `LocalUiPlayerProxy` 并在玩家提交时转发 `LanConnection.SendCommandAsync(decisionId, clientSeq, verb, slot, cardId)`，其余座与 `SelfSeat == 255` 观战注入 `SpectatorNullProxy`），挂载客户端 `PresentationSink`（与单机复用）。
2. **每帧步进**：
   - 先从 `LanConnection` 排空所有已到 `SyncBatch` 进入 `NetworkSyncChannel`；
   - 根据 `UiDetached` 状态决定步进策略：
     - **正常态（`UiAttached`）**：只要通道内有待消费记录，循环 `session.Step(session.Tick + 1)` 推动协程消化完最新批次（遇到等待点自动停住），再调用一次 `TableViewProjection.Project(session.State, ...)` 刷新画面；
     - **追帧态（`UiDetached`）**：`PresentationSink` 自动静默，单帧最多步进较高上限（如 500 步）直至历史追平并消费到 `UiAttached`，随后恢复常规渲染。
3. **本地自动 `Pass` 与输入上行**：
   - 进入多座响应点时，若 `LocalUiPlayerProxy` 本地验证本座无任何合法碰/杠/抢杠动作，则**同一帧静默发送 `Command(decisionId, CommandVerb.Pass)`** 并锁定该 `decisionId`，玩家界面不闪烁无用按钮。
   - 若有合法动作，高亮对应按钮/手牌，点击后先过本地 `CardAndSkillVerifier` 再发送 `Command`，不预测、不提前扣减本地手牌、不回滚，锁定至对应 `ActionAnswer` 消费完成。
   - 倒计时显示取当前决策锚定的 `authorityTick + timeoutTicks - estimatedServerTick`。

## 4. 投影、听牌与代码清理

- **投影统一**：`LanGame` 与 `LocalGame` 直接调用同一个 `TableViewProjection.Project(session.State, ...)`；观战（身份盲与全知）由 `session.State` 里的未知牌或真实手牌自然驱动 `PlayerView` 与 `PanoramaHands`，不需要两套投影逻辑。
- **听牌统一**：移除 `LiveView.BuildTenpai` 的镜像拼装逻辑，`LanGame` 直接沿用 `TableViewProjection` 对 `session.State` 的 `TenpaiHintBuilder` 调用。
- **删档**：删除 `src/Mahjong.Client/View/EventViewCore.cs` 与 `src/Mahjong.Client/View/LiveView.cs`。

## 5. 判据 C1–C9

| 编号 | 判据 |
|---|---|
| C1 | `EventViewCore.cs` 与 `LiveView.cs` 已从仓库移除，项目零引用 |
| C2 | `LanGame` 直接实例化镜像模式同构 `GameSession`，`LocalGame` 与 `LanGame` 共用 `TableViewProjection.Project` |
| C3 | 房主自连 + 远端客机组成 4 人（或含 Bot）局域网对局完整打完 8 局，四端状态与总分一致 |
| C4 | 他人弃牌或补杠进入响应窗口时，无可响应客机静默上报 `Pass` 且界面不闪烁无效操作按钮 |
| C5 | 玩家点击操作发送 `Command(decisionId, ...)` 后防连点锁生效，不预测、不回滚 |
| C6 | 断线 30s 触发 `LAN BOT TAKEOVER` 并由服务端托管；宽限内重连经 `UiDetached` → 历史追帧 → `UiAttached` 无缝接管操作 |
| C7 | 身份盲观战（`SelfSeat == 255`）仅看公开区与手牌张数、禁写上行；全知观战看到四家真手牌 |
| C8 | 听牌提示（标志、胡牌助手弹框、灯泡按钮）在联机模式下功能正常，观战模式下不出现 |
| C9 | 批队列溢出触发 `desync` 断开，坏帧触发 `protocol-error` 断开且不崩溃 |

## 6. 涉及文件与测试

- 删除：`src/Mahjong.Client/View/EventViewCore.cs`、`src/Mahjong.Client/View/LiveView.cs`。
- 修改：`src/Mahjong.Client/Network/LanConnection.cs`、`src/Mahjong.Client/LanGame.cs`、`src/Mahjong.Client/View/TableViewProjection.cs`；新增 `src/Mahjong.Client/Network/NetworkSyncChannel.cs`、`LanUiPlayerProxy.cs`。
- 新增/更新测试（`src/Mahjong.Tests/Session/Network/` & `Reconnect/` & `Spectator/`）：双进程 TCP 环回 8 局对拍测试、断线重连追帧测试、托管与交还测试、身份盲/全知观战只读与可见性测试。
