# Architecture（当前实现地图）

> 组成、tick 循环、seam、扩展点。类型与契约见 [subsystems/](subsystems/) 各页；为什么这么定见 [.agents/notes/](../.agents/notes/README.md)；目标设计见 [DESIGN.md](DESIGN.md)。

## 组成

| 工程 | 内容 | 依赖 |
|---|---|---|
| `Mahjong.Core` | `Rules`（牌/区域/局面/随机/技能与校验器/计分与轮次）、`Flow`（动作树/调度/命令/请求/响应窗口/哈希）、`Content`（内容加载/查表）、`Bot`、`Protocol`（帧/握手/批/同步编解码）、`CoreAssembly` 身份锚点 | 无工程与包引用；`IsAotCompatible`，不引用 Godot/网络/时钟 |
| `Mahjong.Session` | `GameSession`（8 局流程/事件流/请求登记/Bot 驱动）、`LocalSessionFactory`、事件 payload 与读取器、`Stream`（流层：事件种类/可见性/录制接口）、`Replay`（回放文件：Writer/Reader/Recorder/Paths）、`Network`（`Discovery` 发现：请求/应答、房间名录与版本门控；传输与宿主：`TcpSessionHost`/`TcpTransport`、握手与大厅、座位与观战目录、加入客户端） | Core |
| `Mahjong.Client` | Godot 4.7.2 宿主：`LocalGame`（控制器：内容加载/10Hz tick/事件消费/投影/结算层/重开）、`Table`（复用视图，`Render` 只接收 `TableViewState`）、`Input`（鼠标与触摸指针源、`ClickRouter`、唯一命令出口 `InputRouter`）、`View`（投影类型与投影）；`Startup` 承载 `--smoke` 与 `--autoplay`（无 UI 四 Bot 8 局）、`Network`（`RoomList`/`RoomRow` 房间列表占位场景） | Core、Session；`PublishAot`，root 为 Client/Session/Core/GodotSharp |
| `Mahjong.Server` | 控制台入口 `Program.Main`：打印 `M0.1 SERVER OK` 后返回 0 | Core、Session |
| `Mahjong.Tests` | xUnit 六组：`Architecture`、`Content`、`Flow`、`Rules`、`Bot`、`Session` | Core、Session；不引用 Godot 与 Client |

依赖方向 Client → Session → Core、Server → Session → Core，Core 不反向依赖宿主；TFM、Nullable、警告即错误在 `Directory.Build.props`，SDK 由 `global.json` 锁定。

## 核心循环

一个 tick 是一次 `ActionScheduler.Step(tick)`：先 `IRequestRegistry.BeginTick(tick)` 结算超时/取消，再把动作树推进到阻塞或整棵树结束。

`GameAction` 节点持产出 `ActionState` 的协程；每步优先下探未完成子动作（优先级降序、同优先级创建序升序），当前动作未阻塞才 `MoveNext`。

命令不进调度器：调用方在 `Step` 前用 `CommandQueue.DrainForTick(tick)` 取 `ReceivedTick <= tick` 快照并应用，调度器不认识 `GameCommand`。

局面由 `GameState` 承载：`Deal`/`DrawFromWall`/`DrawFromTail`/`Discard`/`DeclareMeld` 维护牌与区域，`Revealed` 是公共揭示区（翻马追加、`Deal` 清空）；`StateHash.Compute` 按布局 3 编码 SHA-256 小写 hex。

事件侧只有 `GameEventArgs`（`GameState` + 可选 `Payload`）与 `Trigger` 基类，没有触发器注册表或派发器。

弃牌响应在调度器之外：`ResponseWindow` 向最多 3 个候选座位开窗、收应答并按固定仲裁键产出 `RequestOutcome`；`WaitRequest` 只等调用方把结算写进 `IRequestRegistry`。

本地会话把各层装成 tick 机器：`GameSession.Step` 先处理到期 Bot 应答，再调 `ActionScheduler.Step`（内部先 `BeginTick` 结算请求），最后记录 tick；单根协程经 `WaitUntil` 等请求结算，事件写进 `SessionEventBuffer`、由 `DrainEvents` 破坏性取出。

轮次驱动 `RoundController` 在没有会话时跑完 8 局：`Deal` 后庄家摸第 14 张，按 `RoundCommand` 脚本出牌或自摸，结算走 `ScoreManager` 暂存→`Release`（流局回滚净 0），每局写回 `PlayerState.Score` 镜像并轮换庄家；`RoundResult` 供会话构造 `RoundEnded` payload。会话侧的 8 局循环另维护 `dealerStreak`，每局随 `RoundStarted` 下发，胡牌按胡牌金额→跟庄→连庄→中马→收尾五步结算，马牌落在 `Revealed`。

Bot 决策也在调度器之外：`SimpleBotPolicy.Decide` 只读 `BotContext`（局面、自身、可用技能、目标弃牌与刚摸的牌）返回 `BotDecision`；自己回合按 七对自摸→普通自摸→出牌，响应窗口按 杠→碰→过，非「过」选择先经 `CardAndSkillVerifier`；策略不消费随机、不改局面，`GameSession` 按 tick 延迟驱动。

客户端：`LocalSessionFactory` 是装配根（内容与查表 → `WinChecker`/`Pcg32`）；`LocalGame` 每帧投影 `TableViewState` 并 `Table.Render`，按 10Hz 累加器调 `GameSession.Step`、每步后 `DrainEvents(0)`；`RoundEnded` 暂停 tick，`GameEnded` 停步，`RESTART` 新建会话、`BACK` 退出。`Startup` 的 `--smoke` 加载内容与查表、30 帧后退出；`--autoplay` 不切 UI，装配四 Bot 会话跑满 8 局后打印 `GAME OK rounds=8` 退出。`LocalGame` 首帧完整渲染后打印一次 `LOCAL READY`，作为 AOT 启动口径终点。

客户端网络镜像：`LanConnection` 是已握手连接的唯一读循环（网络线程按本流可见性策略定长解 `Batch`，Ack 不在本层发）→ `EventViewCore` 逐事件累积 → `LiveView`（`seq` 权威、Ack 出口、张数模型、`ApplyHistory` 补齐）→ `LiveView.Build` 投影 → `Table.Render`；命令上行出口是 `TableViewProjection.IsAllowed` 门禁后的 `LanConnection.SendCommandAsync`。类型与线程模型见 [client.md §7](subsystems/client.md#7-局域网对局)/[§8](subsystems/client.md#8-命令上行)，批与子帧布局见 [protocol §3](specs/protocol.md#3-命令事件)。

房主内嵌会话由宿主线程驱动：`TcpSessionHost.Pump` 每拍五段 —— ① 排空 `AcceptRequest`/`CloseRequest` 与逐连接入站帧（未握手走握手、已握手走命令入站）→ ② `Step(session.Tick + 1)` → ③ 逐连接按绑定座位选流、`Drain(lastSentSeq)` 组 `Batch` → ④ 心跳与 15s 判死 → ⑤ 大厅设置应用、目录对账与 `GameEnded` 关房；`GameSession` 只在该线程内推进。

## Seam

- **SessionStream**：`SessionEventBuffer`（internal）按产出顺序缓存源事件、`Add` 时分配全局 `Seq`；会话装配 6 个 `SessionStream` 实例（4 座 + 观战 + 全景；工厂由 `SessionEventBuffer` 持有、`GameSession.Streams` 委托），各流首次 `Drain`/`GetFramesFrom` 时按 `VisibilityPolicy` 编码并保留整场帧，`DrainEvents` 按 viewer 各持游标；`ISessionStream`/`ISessionStreamFactory`/`StreamEventKind`/`StreamFrame`/`ISessionRecorder` 是公开流面，录制经 `AttachRecorder` 只接全景流，payload 布局见 [T-5 §1.1](milestones/M0.2/T-5-本地会话.md)。
- **Replay**：`Startup` 的 `--record` 装配 `ReplayRecorder`（`LocalSessionFactory` 尾参经 `AttachRecorder` 挂到全景流），录制按 tick 聚批落 `ReplayWriter`：Header → Body → Index → Trailer；`ReplayReader.Open` 一次读全并做结构校验（版本/magic/长度/尾哈希/帧结构/Index），contentHash 由调用方与 `ContentCatalog` 32B 比对；播放侧 `ReplaySource.Open` 复用同一套校验并按 `ReplayClock` 逐顶层帧推进。格式契约见 [replay-format](specs/replay-format.md)。
- **Command**：上行命令模型在 `Flow/Commands.cs`；`GameSession.Submit` 复核座位、开放请求、动词位与动作合法性（`Rules/CardAndSkillVerifier`），只记应答，结算在下一 tick 的 `BeginTick`。
- **ResponseWindow**：`ResponseWindow` 管弃牌响应的开窗、`TrySubmit`/`TryPass`、`Close` 与仲裁，产出 `ResponseResult` 与逐座 `RequestOutcome`；挂接、超时与座位过滤由 `GameSession`/`SessionRequestRegistry` 适配。
- **Flow/Action**：`Flow/` 下的状态类型、`GameAction`、`ActionScheduler`、`IRequestRegistry`、`RequestGroup` 组成纯 C# 编排层，不引用引擎类型，不读墙钟。
- **Content**：`ContentCatalog` 校验 4 个 JSON 与 manifest 哈希，`TableCatalog` 读 6 个 `.bytes`，`ContentPaths` 解析内容根；内容目录由调用方显式传入；客户端美术/字体/音频清单不进 `contentHash`，见 [Note](../.agents/notes/implemented/feature/2026-11-30-m25t1-client-assets-theme.md)。
- **Client 投影/输入**：`TableViewState` 由 `TableViewProjection` 只读 `GameSession.State` 生成，按钮启用由 `LocalGame` 按 `ActiveRequests` 计算后传入；`InputRouter.SubmitVerb` 是唯一 `Submit` 调用点，`Table.Render` 不引用 Session 类型。
- **流私有化**：`RequestOpened` 在流层按 `VisibilityPolicy.CanSeeRequestOpened` 整帧取舍（目标座位与全景各一条，身份盲观战与其他座位无帧），`RequestClosed` 与其余事件仍公开；`GameSession.GetStream` 取 0–3 或 255，观战走 `Streams.ForSpectator()`。
- **网络专有事件**：`0x1B Reveal` 与 `0x1C HandCount` 走 `StreamEventKind`/`StreamKindMap` 与六流广播，`ReplayRecorder` 在录制面跳过两类型（回放 type = —），`ReplayValidation` 仍识别（旧 `.mjr` 可读）。
- **网络发现/传输/观战**：`LanDiscoveryResponder`/`LanDiscoveryClient`（`RoomId` 聚合与版本门控）、`ITransport`/`IConnection`/`TcpSessionHost`/`NetworkSessionAdapter`（单宿主线程 `Pump`、256/64 有界队列、重连全量重放与幂等）、`SpectatorDirectory`（0–254 上限、身份盲/全知分流与只读门禁）；详述见 [network.md](subsystems/network.md)。
- **协议/回放**：格式契约在 [specs/protocol.md](specs/protocol.md)、[specs/replay-format.md](specs/replay-format.md) 与 [specs/discovery.md](specs/discovery.md)；Core 里的协议常量是 `CommandVerb`、`AllowedVerbs`、`RequestKind`、`RequestOutcomeKind`、`ProtocolVersion`、`RulesVersion`。

## 扩展点

- **内容**：改 `content/` 文件必须同步 `manifest.json` 与 `contentHash`，加载器按固定清单校验；格式见 [TABLES.md](TABLES.md)。
- **查表**：`TableCatalog.Load` 一次读入 6 个文件，查询按 `(SuitType, key)` 走字典；新增表要改固定清单与加载代码。
- **流程**：新流程写成 `IEnumerator<ActionState>` 协程，用 `ActionScheduler.CreateAction` 建节点、`GameAction.AddChild` 挂子树。
- **事件/请求**：新事件 = `SessionEventKind` 数值 + `SessionEventBuffer` 的 Emit/Encode + `SessionEventPayloadReader` 读取方法（数值是协议常量，改协议走 [specs](specs/protocol.md)）；新请求复用 `Core.Flow` 的 `RequestKind`/`PendingRequest`，不在 Session 重复定义。
- **技能**：新技能 = 新 `SkillId` 数值 + `Skill` 子类（`Id`/`Validate`/`Commit`）+ 校验器的张数与分派分支；`SkillId` 是协议常量，加技能等于改协议。
- **触发器**：继承 `Trigger` 实现 `Run` 与 `Priority`；派发由外部代码做，调度器不查触发器。
- **宿主**：`Server/Program.cs` 是控制台入口；`Client/Startup.cs` 是场景根节点，AOT root 见 `Mahjong.Client.csproj`。

## 子系统页

- [core.md](subsystems/core.md)：内容加载、查表、牌与区域模型、随机与展示排序、技能与校验器。
- [flow.md](subsystems/flow.md)：Action 树、调度器、命令与请求、响应窗口、状态哈希。
- [scoring.md](subsystems/scoring.md)：计分账本与番种/杠位、轮次驱动、单局结果与排名。
- [bot.md](subsystems/bot.md)：Bot 决策类型、决策顺序、异常边界、确定性与 T-5 接缝。
- [session.md](subsystems/session.md)：会话类型、生命周期、事件流、请求登记、流程与接缝。
- [replay.md](subsystems/replay.md)：回放文件类型、错误分类、写入与读取、播放数据源与时钟、路径与命名。
- [rules.md](subsystems/rules.md)：胡牌判定（查表遍历、七对、鬼牌补齐、胡牌张）。
- [client.md](subsystems/client.md)：启动与菜单、10Hz tick 与暂停、视图投影、输入与命令映射、结算层、局域网对局与命令上行。
- [network.md](subsystems/network.md)：局域网发现、TCP 传输、房主内嵌宿主、重连/托管/幂等、观战与日志标记。

确定性、并发、AOT 与序列化口径见 [src/AGENTS.md](../src/AGENTS.md)；文档 tier 与门禁见 [docs/AGENTS.md](AGENTS.md)。
