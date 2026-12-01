# T-6：局域网客机镜像与 UI 统一（删除 `EventViewCore` / `LiveView`）

状态：见任务表
依赖：[T-4](T-4-单机接入与同构回放.md)、[T-5](T-5-协议与宿主重构及测试迁移.md)
对应 master：[M2.6](../M2.6-同构架构重构.md)
验收：L1（`dotnet build Mahjong.sln -warnaserror`、`dotnet test Mahjong.sln` 0 失败）+ Godot 双进程/四进程 LAN 实测（含重连/托管/观战）；C1–C9 全过。

## 1. 目标

重构 `LanConnection` 与 `LanGame`，让局域网客机、房主自连与观战直接运行同构 `GameSession`（Mirror 模式），复用 T-4 的 `MirrorCatchupRunner` 追帧机制以及与单机同一套 `TableViewProjection`、`TenpaiHintBuilder`、`IPresentationSink`，并彻底删除 `EventViewCore` 与 `LiveView`。

## 2. 客机通道与严格连续 `Seq` 校验（`LanConnection` → `NetworkSyncChannel`）

- **`LanConnection.cs`**：
  - 读循环解码 `FrameTypes.SyncBatch` 为 `SyncRecord` 序列并入队至线程安全有界队列（保留交接容量、实时容量、溢出置 `NeedsResync` 并以 `DesyncReason` 断线、坏帧以 `ProtocolErrorReason` 断线以及 5s/15s 心跳）。
  - 彻底去除基于旧 `StreamFrame` 字节表和 `VisibilityPolicy` 定长反推的逻辑；`SyncRecord` 自带明确编码结构。
- **`NetworkSyncChannel`**（实现 `ISyncChannel`）：
  - 在主线程从 `LanConnection` 排空 `SyncBatch`，基于每流独立连续 `Seq` 做严格校验：整批已应用（`lastSeq <= LastAppliedSeq`）幂等丢弃；部分重叠仅应用后半段；**任何 `seqBase > LastAppliedSeq + 1` 均直接判定真实丢帧失步（置 `NeedsResync` 并以 `DesyncReason` 断线）**，不再靠“跳号猜过滤”；整批应用完毕回调 `LanConnection.SendAck(lastSeq)`。
  - 同时记录最近批的 `(AuthorityTick, LocalMonoTimestamp)` 供表现层估时器计算倒计时。

## 3. `LanGame` 同构运行循环、追帧与隐式自动 Pass

`LanGame.cs` 的 `_Ready` / `_Process` 重写为镜像同构宿主：

1. **初始化**：构造镜像模式同构 `GameSession`（`IRandomSource == null`；`SelfSeat` 0–3 时本座注入 `LanUiPlayerProxy` 将玩家操作转发为 `LanConnection.SendCommandAsync(decisionId, clientSeq, verb, slot, cardId)`，其余座与 `SelfSeat == 255` 观战注入 `SpectatorNullProxy`），挂载与单机复用的客户端 `PresentationSink`。
2. **每帧步进与追帧**：
   - 先从 `LanConnection` 排空所有已到 `SyncBatch` 进入 `NetworkSyncChannel`；
   - `UiDetached` 期间交由 T-4 的 `MirrorCatchupRunner` 有界高速追帧直至消费到 `UiAttached`；
   - `UiAttached` 正常态下循环推进 `session.Step` 消化本帧新到记录直至遇到等待点，随后调用一次 `TableViewProjection.Project(session.State, ...)` 刷新牌桌。
3. **响应窗口、输入上行与倒计时**：
   - 进入并发响应点时，若 `LanUiPlayerProxy` 本地验证本座无合法碰/杠/抢杠动作，**不弹 UI、也不上发 `Pass`**（服务端已对该座隐式自动 Pass）；
   - 若有合法动作，高亮按钮/手牌，点击先过本地 `CardAndSkillVerifier` 预校验再上发 `Command(decisionId, ...)` 并锁定该 `decisionId`，不预测、不提前扣减手牌、不回滚，直到对应 `ActionAnswer` 消费完成；
   - UI 倒计时使用表现层估时器 `LastBatchAuthorityTick + (NowMono - LastBatchMono) * TickRate` 与 `deadlineTick` 做差，逻辑层绝不读取本地时钟或触发超时。

## 4. 投影、听牌与代码清理

- **投影与听牌统一**：`LanGame` 与 `LocalGame` 调用完全相同的 `TableViewProjection.Project(session.State, ...)` 与 `TenpaiHintBuilder`；观战（身份盲与全知）由 `session.State` 内的未知占位或全知牌面自然驱动 `PlayerView` 与 `PanoramaHands`。
- **删档**：删除 `src/Mahjong.Client/View/EventViewCore.cs` 与 `src/Mahjong.Client/View/LiveView.cs`。

## 5. 判据 C1–C9

| 编号 | 判据 |
|---|---|
| C1 | `EventViewCore.cs` 与 `LiveView.cs` 已从仓库移除，项目零引用 |
| C2 | `LanGame` 直接实例化镜像模式同构 `GameSession`，`LocalGame` 与 `LanGame` 共用 `TableViewProjection.Project` |
| C3 | 房主自连 + 远端客机组成 4 人（或含 Bot）局域网对局完整打完 8 局，四端状态与总分一致 |
| C4 | 弃牌/补杠进入恒开窗响应点时，无可响应客机不弹 UI、不上发多余 `Pass`，无人可响应场景 0 额外 RTT 推进 |
| C5 | 玩家点击操作发送 `Command(decisionId, ...)` 后防连点锁生效，不预测、不回滚；倒计时由 `批头 AuthorityTick + 本地单调时钟` 准确显示 |
| C6 | 断线 30s 触发 `LAN BOT TAKEOVER` 并由服务端托管；宽限内重连复用 `MirrorCatchupRunner` 经 `UiDetached` → 历史追帧 → `UiAttached` 无缝接管 |
| C7 | 身份盲观战（`SelfSeat == 255`）仅看公开区与手牌张数、禁写上行；全知观战看到四家真手牌 |
| C8 | 听牌提示（标志、胡牌助手弹框、灯泡按钮）在联机模式下功能正常，观战模式下不出现 |
| C9 | 批序号缺口（`seqBase > LastAppliedSeq + 1`）或队列溢出立刻触发 `desync` 断开，坏帧触发 `protocol-error` 断开 |

## 6. 涉及文件与测试

- 删除：`src/Mahjong.Client/View/EventViewCore.cs`、`src/Mahjong.Client/View/LiveView.cs`。
- 修改：`src/Mahjong.Client/Network/LanConnection.cs`、`src/Mahjong.Client/LanGame.cs`、`src/Mahjong.Client/View/TableViewProjection.cs`；新增 `src/Mahjong.Client/Network/NetworkSyncChannel.cs`、`LanUiPlayerProxy.cs`。
- 新增/更新测试（`src/Mahjong.Tests/Session/Network/`）：双进程 TCP 环回 8 局对拍测试、断线重连追帧实测与 `seqBase` 缺口立即 `desync` 断言。
