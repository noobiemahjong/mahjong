# Agent Note: M2 补 T-2c 客户端可玩接线

Status: implemented — T-2 后确认 M2 缺「客户端镜像/输入接线」交付块；新增 T-2c（依赖 T-2，排 T-3/T-4 前），并同批同步 T-5 依赖与手工链。

## Problem

T-2 §7 只交付占位大厅（`LanHost`/`NetworkLobby`），没有把 `Batch`/`Sync` 帧变成牌桌，也没有把点击变成 `Command` 上行；而 T-3 §3 的 `detached`/`attached` 追帧、T-4 §3 的观战投影、T-5 §3 步 2 的「4 真人连打 8 局」都以该能力存在为前提。M2 五篇规格中没有任务拥有它，T-5 手工验收链按现状不可执行。

可复用资产已在仓内：M0.2 的 `Table`/`TableViewState`/`InputRouter`/`ClickRouter`、M1 的 `ReplayView`（已能把 `0x10`–`0x1A` 帧还原成 `TableViewState`）、T-2 的帧与编解码。不做：T-3/T-4 交付后仍不可玩，T-5 收口只能停在 L1 与文档。

## Decision

1. 新增 M2 任务 **T-2c**（依赖 T-2，验收 L2），规格 [T-2c 客户端网络镜像与输入接线](../../../../docs/milestones/M2/T-2c-客户端镜像与输入接线.md)，排在 T-3/T-4/T-5 之前；master 任务表加行。
2. 协议零改动：复用 T-2 帧表与 `0x10`–`0x1C` 事件；不新增 `CommandVerb`（1–5 对局、6/7 大厅）。
3. 实现复用：子帧/批解码下沉为 `Mahjong.Session/Stream` 的公共 `StreamSubFrameReader`/`BatchFrameReader`（长度表单一来源、可单测），`ReplayValidation` 委托它；`LanConnection` 从 `NetworkLobby` 抽出；`ReplayView` 的事件应用核心抽为 `EventViewCore`，`ReplayView` 与 `LiveView` 共用（M1 金标回放作回归闸）；`InputRouter` 改为注入 `ICommandSink`，保留 `GameSession` 重载使单机零变化。
4. 房主必须能玩：`--host` 进程以回环客户端自加入座位 0（用户 2026-11-13 明确要求；房主 = 首个 `role=0` Hello，与 [DESIGN §11.1](../../../../docs/DESIGN.md) 的房主退出语义一致），自加入先于发现广播，房主窗口停在 `LanHost` 大厅并由座位 0 发 verb 6；据此同批更新 T-5 的依赖列、§3 步 1/步 2、§6 A-1 与 §8 实施前置（`CR-M2T2C-01` 关闭）。
5. 文档以独立对抗审计的 blocker 为修订依据：`Batch` 子帧无长度前缀（长度表下沉为公共读取器）、`requestId` 由服务端 `RequestOpened` 发放、`0x03/0x04` 作为子帧、`0x1C` 无生产方、Client 无自动测试（回放探针+手工链取证）、连接所有权交 `LanMatch`、房主 `Start` 落在 `LanHost` 而非牌桌。

## Alternatives considered

- **并入 T-5**：T-5 从「收口」变成「实现 + 收口」，可玩风险集中在最后一棒，且 T-5 手工链仍要先补实现才可执行。
- **先做 T-3/T-4，可玩留到 T-5**：两者有独立 L1 验收，但用户不可见；T-5 前仍不可玩，风险后移且放大。
- **复制 `ReplayView` 另写一套 LAN 视图**：两套事件规则易漂移，弃用；改为抽 `EventViewCore` 共用。
- **新增专用帧/回执**：v1 无回执帧（T-2 §6），本地预测与确认机制不在本档，维持「发即完成、以回显为准」。

## Consequences

代码：实现批将改 `Mahjong.Core/Protocol`（`BatchCodec`）、`Mahjong.Client/{Network,View,UI}`（`LanConnection`/`LanGame`/`LiveView`/Startup 菜单/RoomList 入口）、`Mahjong.Client/Input`（`ICommandSink`），并小改 `ReplayView` 内部结构（公开面不变）。

文档：M2 master 任务表增行；T-2c 页由 16384→32768 B（实测 26.3 KB：施工级公开面/只增改动清单/子帧长度核对表/C1–C12/双进程手工链/CR 表，按审计修订后无法再压到 24 KB；长度表已先下沉为 Session 公共读取器，文档只留核对表）、T-5 页 18432→20480 B（新增依赖、自加入与步 1–2 措辞）、本 Note 8192 B（registry 与 baseline 同批）；`architecture`/`client` 页与 T-5 依赖在实现批与收口批更新；变异台账候选在实现批登记（未跑）。

验收：T-5 的 §3 九步链要等 T-2c + T-3 + T-4 全部完成；T-2c 自己的 L2 证据为两机/双进程 2 真人 + 2 Bot 完成 ≥1 局、全量单测 0 失败、doc-gate 0 errors。
