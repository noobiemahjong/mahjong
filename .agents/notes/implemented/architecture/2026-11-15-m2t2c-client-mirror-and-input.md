# Agent Note: 客户端镜像与输入出口：可见性定长、跳号即过滤、事件内核共用

Status: implemented — `Batch` 子帧长度由接收方按本流可见性策略判定（不加形态标记）、`seq` 前向跳号按可见性过滤处理（不重编号）、事件应用抽到 `EventViewCore` 后 `ReplayView` 行为不变。（已被 [2026-12-01-sgs-isomorphic-flow-refactor.md](2026-12-01-sgs-isomorphic-flow-refactor.md) 替代：`EventViewCore` 与 `LiveView` 已移除，客户端统一运行同构 `GameSession` 镜像）

## Problem

T-2c 要把已握手连接接成可玩的牌桌，三处判据一错就会要么改协议、要么把可见性过滤当失步、要么让回放与实时视图分叉：

1. `Batch` 子帧没有长度前缀，`Deal`/`HandSync` 的 payload 长度取决于该座手牌对本流是否可见（`StreamPayloadEncoder.EncodeHand`）。若在线上补一个「形态字节」或给子帧加长度前缀，六条流共用的字节表就要改、`protocolVersion` 跟着涨，收益只是省一次策略查表。
2. 座位流对不可见事件整帧跳过、不占 `seq`，批基因此天然跳号。把跳号判成失步，0–3 每个座位流在第一次他人摸牌时就断线；改成服务端按流重编号，`seq` 就不再是全局事件序，`Ack` 与 `Resume` 的语义要重定义。
3. 回放视图已在 `ReplayView` 逐事件累积并带一套语义校验；LAN 实时视图另写一份，两边的手牌/副露/张数口径会在下一次改动时分叉。

## Decision

1. **可见性策略定长**（[protocol §3](../../../../docs/specs/protocol.md#3-命令事件)、[client §7](../../../../docs/subsystems/client.md#7-局域网对局)）：`StreamSubFrameReader.TryRead` 用 `VisibilityPolicy.CanSeeTileOf` —— 可见读 `2 + 2×count`，他座与观战读 `seat u8, count u8` 两字节；判据与编码侧 `StreamPayloadEncoder.EncodeHand` 同一函数，线上字节不变、不新增形态标记。长度表与批布局只在 Session 公共读取器（`StreamSubFrameReader`/`BatchFrameReader`），客户端不自造第二份。
2. **前向跳号 = 可见性过滤**（`LiveView.ApplyBatch`，CR-20）：`seqBase > LastAppliedSeq + 1` 照常应用、推进到 `seqBase + count − 1`、照常 `Ack`，只累计 `SkippedSeqGapCount`/`SkippedSeqFrameCount` 作证据；`NeedsResync` 只留给真故障（seq 回绕），由 `ApplyHistory` 补齐后清零。
3. **事件内核共用**（`EventViewCore`，internal）：`ReplayView` 与 `LiveView` 都只经 `EventViewCore.Apply` 累积，差异只在投影 —— `ReplayView` 固定观察者座 0、四家真手牌；`LiveView.Build(viewerSeat)` 按相对座位旋转、只给本座真牌面。抽取只搬状态与校验，不改回放口径：座位 0 视角、`HandTiles`/`RevealedTiles` 填充与 `Reset` 后重放同快照都不变。

## Alternatives considered

- **子帧带内标记形态（或长度前缀）**：解码端不必查策略，但六条流共用的字节表要加字段、`protocolVersion` 递增，还破坏「同一份流字节按视角解释」的既有契约；只有将来出现第三种形态且无法由策略区分时才重开。
- **服务端按流重编号 seq**：客户端不再跳号，但 `seq` 从全局事件序退化成每流计数，`Ack` 的跨流含义、`Resume` 的「从 seq=1 全量重放该座位流」与抓包对照全要重定义。
- **跳号即失步（置 `NeedsResync` 或直接关连接）**：实现最短，但每个座位流在第一次他人摸牌时都会断，`ApplyHistory` 也补不回「本来就不该可见」的帧。
- **`LiveView` 自写一套事件累积**：LAN 与回放各一份手牌/副露/张数表，`MeldKind` 扣减与语义校验会分叉；抽取的代价只是一层 internal 类型。
- **客户端复用 `GameSession` 跑权威**：`GameSession` 带调度器与 Bot 驱动，接进 UI 等于把服务端搬进客户端，「不预测、不回滚、不重发」的口径随之失效。

## Consequences

- 协议面：`Deal`/`HandSync` 只以 `Batch` 子帧 `0x03`/`0x04` 出现（回放档只收 `0x03`），`0x1C` 是远端张数的独立来源，玩家张数由 `0x03`/`0x04` 的 `count` 起算、`0x1C` 到达则覆盖；字节表仍只有 Session 读取器一处。
- 证据面：跳号容忍、`Ack` 只在整批应用成功后发一次、坏帧 `protocol-error` 不写 stderr，均由结构断言与双进程链覆盖；变异登记见 [变异台账](../../../../docs/reference/mutation-ledger.md)（ML-237 起，未跑）。
- 文档面：类型与线程模型归 [client §7/§8](../../../../docs/subsystems/client.md#8-命令上行)，批与子帧布局归 [protocol §3](../../../../docs/specs/protocol.md#3-命令事件)，本页只留三处取舍。
