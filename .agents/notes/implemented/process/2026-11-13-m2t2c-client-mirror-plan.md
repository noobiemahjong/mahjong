# Agent Note: M2 补 T-2c 客户端可玩接线

Status: implemented — T-2 后确认 M2 缺「客户端镜像/输入接线」交付块；新增 T-2c（依赖 T-2，排 T-3/T-4 前），T-5 依赖与手工链同批同步。

## Problem

T-2 §7 只交付占位大厅（`LanHost`/`NetworkLobby`），没有把 `Batch`/`Sync` 帧变成牌桌、也没有把点击变成 `Command` 上行；而 T-3 §3 的 `detached/attached`、T-4 §3 的观战投影、T-5 §3 步 2 的对局链都以该能力为前提。M2 五篇规格无任务拥有它，T-5 手工链按现状不可执行。

可复用资产已在仓内：M0.2 的 `Table`/`TableViewState`/`ClickRouter`、M1 的 `ReplayView` 事件应用内核、T-2 的帧与握手。不做：T-3/T-4 交付后仍不可玩。

## Decision

1. 新增 M2 任务 **T-2c**（依赖 T-2，排 T-3/T-4 前），规格 [T-2c](../../../../docs/milestones/M2/T-2c-客户端镜像与输入接线.md)；master 任务表加行，T-5 依赖列/§3 步 1–2/§6 A-1/§8 前置同批同步（CR-M2T2C-01）。
2. 协议零改动：不新增帧类型与 `CommandVerb`；protocol §3:44-45 与 T-1 §2 的「Deal/HandSync 不占 eventType」「0x1C 唯一来源」两处措辞由实施批按 CR-02/CR-06 修订。
3. 子帧/批解码下沉 `Mahjong.Session/Stream`：`StreamSubFrameReader` 按 `Replay/Live` 两档过滤（回放继续拒收 0x04），`SubFrameError` 区分 `Unsupported/Truncated/BadAnswerLength` + `requiredBytes` 供回放映射 `FrameType/BatchMismatch` 文案（段名与 expected/actual 留 `ReplayValidation`）；`BatchFrameReader` 解 18B 批头；`ReplayValidation` 委托它。`InputRouter` 不改；客户端逻辑无自动测试（Tests 不引用 Client），证据是回放探针 + 双进程手工链。
4. **入口以 UI 为准**：主界面→局域网→房间列表（创建房间/加入/观战/手动 IP）→大厅→牌桌；创建房间在同进程起宿主并切 `UI/LanHost`。`--host/--join/--spectate` 只作开发/自动化快捷方式，不参与手工验收。房主可玩：UI 创建后 `LanHostMode.Start(options, Startup.Content, deferAdvertising:true)` 切 `UI/LanHost`（房主自加入只此一处，`UI/NetworkLobby` 不承担 Host），由它内建 `NetworkLobby` 自加入（`RoomCandidate.CreateLocal` + 宿主内容哈希）→ `LAN JOINED seat=0`（由 `NetworkLobby` 打印，唯一一次）→ `BeginAdvertising()`（失败 `LAN HOST FAILED` + 退 1）→ 大厅 `Start` → `Playing` 切 `LanGame`。客户端加入走 `UI/NetworkLobby`（内嵌 `RoomList` 子实例，只经 `AttachRoomList` 订阅），连接由 `NetworkLobby.Detach()` 交 `LanMatch`；`LanConnection` 缓存 16 批兜住交接期；进程内 `ContentCatalog` 单例（`Startup.Content`）。
5. 可见与数据：`Table` 增 `HandCount/Revealed/StateMark` 并扩展 `SamePlayer` 比较；`MeldKind`→手牌扣减表（Pong 2/KongExposed 3/KongConcealed 4/KongSupplement 1）；`0x1C` 无生产方，张数由 0x03/0x04 count 起算；`RequestOpened.Allowed` 只在 emit 时按 verifier 收窄（`PendingRequest.Allowed` 与拒绝原因不变）；`GameEnded` 长度按 `payload[20]`；命令线上 21B 无 seat。
6. 文档经五轮独立对抗审计（9B/15M → 6B/13M → 1B/8M → 0B/2M → PASS 0B/0M）驱动修订；开工以第五轮 PASS 为准。

## Alternatives considered

- **并入 T-5**：收口任务变实现+收口，可玩风险集中在最后一棒，且 T-5 手工链仍要先补实现。
- **先做 T-3/T-4，可玩留到 T-5**：两者有独立 L1，但用户不可见，风险后移放大。
- **复制 `ReplayView` 另写 LAN 视图**：两套事件规则易漂移；改抽 `EventViewCore`（`Build` 不共享）。
- **客户端加 `GameState/TableCatalog` 复刻校验**：与 D-M2-02（客户端不持有权威）冲突；改为服务端收窄 `Allowed`。

## Consequences

代码：`Mahjong.Session/Stream` 新增两个公共读取器、`GameSession.cs:358` 的 emit 收窄、`RoomCandidate.CreateLocal`；`Mahjong.Client` 新增 `LanConnection`/`LanMatch`/`EventViewCore`/`LiveView`/`LanGame`，改 `NetworkLobby`（Detach/内容哈希）、`UI/NetworkLobby`、`UI/LanHost`、`Startup`（菜单/Content/模式）、`Table`（三节点与刷新比较）。

文档：master、T-5、本页、`architecture`/`client`、`cookbook/run`/`play`（启动入口改菜单，CR-07）、`cookbook/lan`（T-5 建页并入手工链）、预算 json/baseline、台账续号（未跑）、CR-01…07；实现批修订 protocol §3 两处措辞与 `client.md` 的 `MeldKind` 扣减表。

预算：T-2c 页 32768 B（实测 29.4 KB；施工级签面与判据无法再压，超 24 KB 上限）、T-5 页 20480 B（实测 19.0 KB，含自加入措辞）、本 Note 8192 B。

验收：T-5 九步链在 T-2c + T-3 + T-4 之后才可执行；T-2c 自身证据为两机/双进程 2 真人 + 2 Bot ≥1 局、全量单测 0 失败、doc-gate 0 errors。
