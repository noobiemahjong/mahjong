# Agent Note: 回归 SGS 同构镜像模型——非阻塞协程、同步原语与统一 GameSession

Status: proposed — 拟按 M2.6 分七阶段重构，使单机、服务端、局域网客机、观战与回放共用同一套 GameSession 流程，取代 EventViewCore 与 RequestOpened。

## Problem

当前实现的 [docs/architecture.md](../../../../docs/architecture.md) 与原设计基线 [docs/DESIGN.md](../../../../docs/DESIGN.md)（D0、§3.1 关键约定 2、§6.3、§7.1）存在结构性偏离。此前在 [2026-10-28-local-view-vs-mirror.md](../../implemented/architecture/2026-10-28-local-view-vs-mirror.md) 与 [2026-11-15-m2t2c-client-mirror-and-input.md](../../implemented/architecture/2026-11-15-m2t2c-client-mirror-and-input.md) 的演进中，系统演化为「服务端跑 `GameSession` 并向流下发 15 种状态结果事件与 `RequestOpened`，客户端用 `EventViewCore` / `LiveView` 记账累积状态，回放用 `ReplayView` 记账」的双份状态机架构。这一架构偏离了参考仓 `E:\learn\sgs`「客户端与服务端共走同一套游戏流程、不发 Ask 包、只同步揭示与权威答案」的原始学习与工程目标，同时导致每新增玩法、规则分支或 M2.5 T-5 表现动效时都需要双端同步维护事件定义与状态转移表。

## Decision

回归 SGS 同构镜像模型，并结合本仓已有的 .NET 10 NativeAOT 与单线程 tick 引擎底座制定以下设计（落地规划见 [M2.6 同构架构重构](../../../../docs/milestones/M2.6-同构架构重构.md)）：

1. **保留 `ActionScheduler` 非阻塞协程取代 SGS 阻塞线程**：不采用 SGS 的独立线程 + `Semaphore.WaitOne` + `Thread.Abort`（.NET 10 已移除且不利于 Godot 移动端与 NativeAOT），继续以单线程 `yield return ActionState.WaitUntil(...)` 推进同构 `GameSession`，保证无锁与确定性。
2. **未知牌占位与就地揭示**：`TileZone` 允许多个 `Tile.Unknown`（`Id = 0`）占位并新增 `RevealAt(slot, tile)`，`GameState` 新增 `DealUnknown(bankerSeat)`。权威端持有真实洗牌结果；镜像端以未知牌起手，在发牌、摸牌、出牌、副露、翻马与摊牌节点按可见性先消费揭示再执行同一份规则状态转移与 `ScoreManager` 结算。
3. **消除隐藏信息分支漂移**：将自己回合的自摸、自杠与出牌合并为单一 `AskTurnAction(seat)` 决策点，由当前座位在本地计算可选项；将弃牌响应窗口与抢杠响应窗口改为 `SyncValue(HasResponseWindow)` + 统一并发响应点（不可响应座位自动静默上发 `Pass`，服务端按既定仲裁键裁决并广播唯一 `ActionAnswer`），确保两端协程走过完全相同的分支序列。
4. **四类同步原语取代 15 种结果事件与 `RequestOpened`**：线上与回放流收敛为 `SyncValue`、`CardReveal`、`ActionAnswer` 与 `SeatControl`（含 `UiDetached` / `UiAttached` 重连追帧标记）；上行 `Command` 按两端同构递增的 `DecisionId`（对应 SGS `QuestionId`）做幂等去重与乱序拦截。
5. **五端统一驱动与表现解耦**：单机、局域网房主、局域网客机、观战与回放全部直接运行同一套 `GameSession`，删除 `EventViewCore`、`LiveView` 及 `ReplayView` 的手牌/副露账本，统一通过 `TableViewProjection.Project(session.State, ...)` 渲染；表现动画与音效统一由纯表现接缝 `IPresentationSink` 驱动。
6. **插队于 M2.5 表现收尾与 M3 公网之前**：以独立里程碑 M2.6（T-1..T-7）分七阶段渐进迁移，T-3..T-6 期间允许新旧会话类短暂并存以保持主干可构建，T-7 完成旧流清理、文档对齐与 AOT 冒烟收口后再继续推进 M2.5 T-5..T-7 与 M3。

## Alternatives considered

- **维持现有事件 apply 架构并反向修改 DESIGN.md**：改动成本最低、无需重写测试，但保留两套状态机与 `RequestOpened` 协议，违背参考 `E:\learn\sgs` 的同构设计初衷，后续扩展新规则与复杂表现持续受制。
- **直接照搬 SGS 多线程阻塞 `IPlayerProxy`**：无需改写等待模型，但依赖已废弃的 `Thread.Abort` 与跨线程锁/信号量，与本仓 `src/AGENTS.md` 单线程 tick 与移动端 NativeAOT 约束冲突。
- **保留 `RequestOpened` 仅在客户端补跑校验器**：无法消除客户端独立事件记账本 `EventViewCore`，客户端仍然不跑流程，未达到同构镜像目标。
- **推迟到 M3 公网服务器或 M4 再重构**：M3 与 M2.5 T-5/T-6 会在旧流格式与旧事件模型上继续叠加大量代码（房间下载回放、动效事件、局间确认协议），届时返工成本成倍放大。

## Consequences

- **协议与回放不向前兼容**：`ProtocolVersion` 与 `.mjr` 文件格式版本均需递增，既有金标 `.mjr` fixture 需在 T-6 按新全景同步流重录。
- **测试套件按阶段重写**：`src/Mahjong.Tests/Session/` 下绑定 15 种事件、`RequestOpened` 与旧流字节表的测试随 T-3..T-7 分批迁移至同构内存多端对拍与新协议测试。
- **新增 Desync 风险与兜底手段**：同构架构要求两端对同步原语的消费顺序严格一致；通过成对封装读写路径、单一化隐藏信息决策点，并在测试中对每步 `StateHash.ComputePublicView` 做双端比对来拦截流错位。
- **里程碑治理与文档同步**：M2.5 T-5..T-7 与 M3 暂由 M2.6 前置约束；待 M2.6 T-7 收口时将本 Note 迁入 `implemented/architecture/`，为被取代的旧架构 Note 添加交叉引用，并同步更新 `architecture.md`、`subsystems/` 与 `specs/`。
