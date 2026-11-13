# Agent Note: M2 补 T-2c 客户端可玩接线

Status: implemented — T-2 完成后确认 M2 缺「客户端镜像/输入接线」交付块；新增 T-2c 任务与实施规格（未开工），排在 T-3/T-4 之前。

## Problem

T-2 §7 只交付占位大厅（`LanHost`/`NetworkLobby`），没有把 `Batch`/`Sync` 帧变成牌桌，也没有把点击变成 `Command` 上行；而 T-3 §3 的 `detached`/`attached` 追帧、T-4 §3 的观战投影、T-5 §3 步 2 的「4 真人连打 8 局」都以该能力存在为前提。M2 五篇规格中没有任务拥有它，T-5 手工验收链按现状不可执行。

可复用资产已在仓内：M0.2 的 `Table`/`TableViewState`/`InputRouter`/`ClickRouter`、M1 的 `ReplayView`（已能把 `0x10`–`0x1A` 帧还原成 `TableViewState`）、T-2 的帧与编解码。不做：T-3/T-4 交付后仍不可玩，T-5 收口只能停在 L1 与文档。

## Decision

1. 新增 M2 任务 **T-2c**（依赖 T-2，验收 L2），规格 [T-2c 客户端网络镜像与输入接线](../../../../docs/milestones/M2/T-2c-客户端镜像与输入接线.md)，排在 T-3/T-4/T-5 之前；master 任务表加行。
2. 协议零改动：复用 T-2 帧表与 `0x10`–`0x1C` 事件；不新增 `CommandVerb`（1–5 对局、6/7 大厅）。
3. 实现复用：`BatchCodec` 落 `Core.Protocol`（与服务端 `BatchEncoder` 对称、可单测）；`LanConnection` 从 `NetworkLobby` 抽出；`ReplayView` 的事件应用核心抽为 `EventViewCore`，`ReplayView` 与 `LiveView` 共用（M1 金标回放作回归闸）；`InputRouter` 改为注入 `ICommandSink`，保留 `GameSession` 重载使单机零变化。
4. 房主进程以回环客户端加入座位 0（房主 = 首个 `role=0` Hello，与 [DESIGN §11.1](../../../../docs/DESIGN.md) 的房主退出语义一致），房主窗口进对局并可由座位 0 发 verb 6。
5. 房主必须能玩：`--host` 进程以回环客户端自加入座位 0（用户 2026-11-13 明确要求），房主窗口即牌桌；据此同批更新 T-5 页的依赖列、§3 步 1/步 2、§6 A-1 与 §8 实施前置（`CR-M2T2C-01` 在本次同步中关闭）。

## Alternatives considered

- **并入 T-5**：T-5 从「收口」变成「实现 + 收口」，可玩风险集中在最后一棒，且 T-5 手工链仍要先补实现才可执行。
- **先做 T-3/T-4，可玩留到 T-5**：两者有独立 L1 验收，但用户不可见；T-5 前仍不可玩，风险后移且放大。
- **复制 `ReplayView` 另写一套 LAN 视图**：两套事件规则易漂移，弃用；改为抽 `EventViewCore` 共用。
- **新增专用帧/回执**：v1 无回执帧（T-2 §6），本地预测与确认机制不在本档，维持「发即完成、以回显为准」。

## Consequences

代码：实现批将改 `Mahjong.Core/Protocol`（`BatchCodec`）、`Mahjong.Client/{Network,View,UI}`（`LanConnection`/`LanGame`/`LiveView`/Startup 菜单/RoomList 入口）、`Mahjong.Client/Input`（`ICommandSink`），并小改 `ReplayView` 内部结构（公开面不变）。

文档：M2 master 任务表增行；T-2c 页登记 24576 B（实测 18136 B）、T-5 页 18432→20480 B（新增依赖与自加入措辞）、本 Note 8192 B（registry 与 baseline 同批）；`architecture`/`client` 页与 T-5 依赖在实现批与收口批更新；变异台账候选在实现批登记（未跑）。

验收：T-5 的 §3 九步链要等 T-2c + T-3 + T-4 全部完成；T-2c 自己的 L2 证据为两机/双进程 2 真人 + 2 Bot 完成 ≥1 局、全量单测 0 失败、doc-gate 0 errors。
