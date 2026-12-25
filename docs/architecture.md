# Architecture（当前实现地图）

> 组成、tick 循环、seam、扩展点。类型与契约见 [subsystems/](subsystems/) 各页；为什么这么定见 [.agents/notes/](../.agents/notes/README.md)；目标设计见 [DESIGN.md](DESIGN.md)。

## 组成

| 工程 | 内容 | 依赖 |
|---|---|---|
| `Mahjong.Core` | `Rules`（牌/未知牌哨兵/区域/局面/随机/技能与校验器/计分与轮次）、`Flow`（动作树/调度/命令/请求/响应窗口/哈希）、`Content`（内容加载/查表）、`Bot`、`Protocol`（帧/握手/SyncBatch/Sync 编解码）、`CoreAssembly` 身份锚点 | 无工程与包引用；`IsAotCompatible`，不引用 Godot/网络/时钟 |
| `Mahjong.Session` | `GameSession`（8 局同构权威与镜像流程/座位状态机/超时与仲裁）、`LocalSessionFactory`、`Sync`（四类 `SyncRecord` 原语、`ISyncChannel`、`AuthoritySyncChannel`/`MirrorSyncChannel`/`SyncStreamHub`/`ISyncRecorder`、`IPlayerProxy`/`IPresentationSink`、`MirrorCatchupRunner`）、`Replay`（v2 同构回放：Writer/Reader/Recorder/Source/Paths）、`Network`（`Discovery` 发现与版本门控；传输与宿主：`TcpSessionHost`/`TcpTransport`/`NetworkSessionFactory`、握手与大厅、座位与观战目录、加入客户端） | Core |
| `Mahjong.Client` | Godot 4.7.2 宿主：`LocalGame`（单机权威控制器）、`LanGame`（局域网与观战同构镜像控制器）、`ReplayView`/`ReplayScene`（全景同构回放）、`Table`（复用视图，`Render` 只接收 `TableViewState`）、`Input`（鼠标与触摸指针源、`ClickRouter`、命令出口 `InputRouter`）、`View`（投影类型与 `TableViewProjection`）；`Startup` 承载 `--smoke` 与 `--autoplay`、`Network`（`LanConnection`/`NetworkSyncChannel`/`LanUiPlayerProxy`/`RoomList`） | Core、Session；`PublishAot`，root 为 Client/Session/Core/GodotSharp |
| `Mahjong.Server` | 无头公网宿主（`--serve`）：`RoomManager`、`MultiRoomTcpHost`、HTTP Minimal API（`ServerWebApp`）、30 局回放仓库（`FileReplayStore`）与 JSON Lines 日志；保留 `--host` 单房模式 | Core、Session |
| `Mahjong.Tests` | xUnit 六组：`Architecture`、`Content`、`Flow`、`Rules`、`Bot`、`Session`（含 7 端同构对拍与 200-seed 回归） | Core、Session；不引用 Godot 与 Client |

依赖方向 Client → Session → Core、Server → Session → Core，Core 不反向依赖宿主；TFM、Nullable、警告即错误在 `Directory.Build.props`，SDK 由 `global.json` 锁定。

## 核心循环

一个 tick 是一次 `ActionScheduler.Step(tick)`：先执行注册表拍头钩子，再把动作树推进到阻塞或整棵树结束。

`GameAction` 节点持产出 `ActionState` 的协程；每步优先下探未完成子动作（优先级降序、同优先级创建序升序），当前动作未阻塞才 `MoveNext`。

局面由 `GameState` 承载：`Deal`/`DrawFromWall`/`DrawFromTail`/`Discard`/`DeclareMeld` 维护牌与区域，`Revealed` 是公共揭示区（翻马追加、`Deal` 清空）；镜像端他家暗牌与牌墙以 `Tile.Unknown`（`TileType.Unknown`，`Id = 0xFFFF`）占位，经 `TileZone.RevealAt` 就地幂等揭示；`StateHash.Compute` 与 `StateHash.ComputePublicView(viewerSeat)` 分别输出全量与视角公开视图 SHA-256 小写 hex。

事件侧只有 `GameEventArgs`（`GameState` + 可选 `Payload`）与 `Trigger` 基类，没有触发器注册表或派发器。

同构会话 `GameSession` 同时承担权威（`IsAuthority = true`，持 `Pcg32` 与 `AuthoritySyncChannel`）与镜像（`IsAuthority = false`，`IRandomSource == null`，持 `IMirrorSyncChannel`）：单根非阻塞协程 `RunGameLoop` 跑满 8 局，每拍先扫宽限到期并推进代理决策，再在所有随机/揭示/决策汇合点走成对 `ISyncChannel` API（`TrySyncValue`/`TrySyncReveal`/`TrySyncAnswer`），权威发布真值并扇出 6 条视角流，镜像按序消费本视角流推进同一份 `GameState`。

自己回合合并为单一 `DecisionKind.TurnAction` 决策点；弃牌与抢杠响应窗口恒开窗，权威端对无合法动作座位同拍内部置 `Pass`（无人可响应时零额外 RTT 直出裁决），有合法动作座位由对应 `IPlayerProxy` 提交或到期自动裁决；表现层更新统一经 `IPresentationSink` 回调，不产生任何询问类事件。

轮次驱动 `RoundController` 在无会话单测时跑完 8 局；会话侧的 8 局循环维护 `dealerStreak`，胡牌按胡牌金额→跟庄→连庄→中马→收尾五步结算，马牌落在 `Revealed`。

Bot 决策在调度器之外：`TableBotPolicy.Decide` 为默认会话策略（基于 `ai_dictionary_*` 牌效表、听牌剩余张数与零假阴性剪枝），`SimpleBotPolicy` 保留为合法基线；`BotPlayerProxy` 在决策打开后延迟 `max(1, ceil(TickRate × 1000 / 1000))` 拍提交，非「过」选择先经 `CardAndSkillVerifier`。

客户端单机：`LocalSessionFactory.CreateSinglePlayer` 装配权威 `GameSession`；`LocalGame` 按 10Hz 累加器调 `GameSession.Step`，每帧通过 `TableViewProjection.Project` 读取 `GameSession.State` 并调 `Table.Render`；`Startup` 的 `--smoke` 加载内容与查表、30 帧后退出，`--autoplay` 跑满四 Bot 8 局后打印 `GAME OK rounds=8` 退出；`LocalGame` 首帧完整渲染后打印一次 `LOCAL READY`。

客户端局域网与观战：`LanConnection` 在网络线程按 `SyncBatchCodec` 解码 `0x23 SyncBatch` 入队 → `NetworkSyncChannel` 喂入 `LocalSessionFactory.CreateMirror` 装配的镜像 `GameSession`（通过 `MirrorCatchupRunner` 驱动追帧与实时帧，带外 `UiAttachMode` 控制追帧期表现层静默）→ `TableViewProjection.Project` 直接从镜像 `GameSession.State` 投影 → `Table.Render`；玩家交互由 `LanUiPlayerProxy` 经 `LanConnection.SendCommandAsync` 上行。

房主内嵌会话由宿主线程驱动：`TcpSessionHost.Pump` 每拍五段 —— ① 排空 `AcceptRequest`/`CloseRequest` 与逐连接入站帧（未握手走握手、已握手走命令入站）→ ② `GameSession.Step(session.Tick + 1)` → ③ 逐连接按绑定视角从 `SyncStreamHub` 取增量记录经 `BatchAssembler` 组 `0x23 SyncBatch` 下发 → ④ 心跳与 15s 判死 → ⑤ 大厅设置应用、目录对账与终局关房；`GameSession` 只在该线程内推进。

## Seam

- **同构同步层（`Mahjong.Session.Sync`）**：四类同步原语 `SyncValue`/`CardReveal`/`ActionAnswer`/`SeatControl` 统一封装在 `SyncRecord`；`SyncStreamHub` 维护 6 条独立连续 `Seq`（1..N）的视角流（4 座 + 身份盲观战 + 全景 255）；`AuthoritySyncChannel` 发布记录并扇出 6 流，`IMirrorSyncChannel`/`MirrorSyncChannel` 在镜像端消费并按本视角驱动 `GameSession`。
- **代理与表现层接缝**：`IPlayerProxy`（`LocalUiPlayerProxy`/`BotPlayerProxy`/`RemotePlayerProxy`/`SpectatorNullProxy`）封装决策入口；`IPresentationSink`（`NullPresentationSink` 与客户端表现层实现）在 `GameSession` 关键节点回调牌桌动效、音效与结算弹窗，重连/观战/回放追帧期间通过 `UiAttachMode` 静默。
- **Replay**：`Startup` 的 `--record` 装配 `ReplayRecorder`（实现 `ISyncRecorder` 挂接 `SyncStreamHub` 全景流 255，跳过 `UiAttachMode`），按 tick 聚批写 v2 `.mjr`（Header → Body `0x01 SyncBatch` → Index → Trailer，Trailer 存 `StateHash.ComputePublicView(255)`）；`ReplayReader.Open` 一次读全校验，`ReplaySource` 与 `MirrorCatchupRunner` 驱动全景镜像 `GameSession` 重建任意帧。格式契约见 [replay-format](specs/replay-format.md)。
- **Command**：上行命令模型在 `Flow/Commands.cs`；`GameSession.Submit` 复核座位、当前 `ActiveDecision`、动词位与动作合法性（`Rules/CardAndSkillVerifier`），只记应答，结算在 `Step` 推进时统一落 `ActionAnswer`。
- **Flow/Action**：`Flow/` 下的状态类型、`GameAction`、`ActionScheduler`、`ResponseWindow`、`StateHash` 组成纯 C# 编排层，不引用引擎类型，不读墙钟。
- **Content**：`ContentCatalog` 校验 4 个 JSON 与 manifest 哈希，`TableCatalog` 读 6 个 `.bytes`，`ContentPaths` 解析内容根；客户端美术/字体/音频清单不进 `contentHash`，见 [Note](../.agents/notes/implemented/feature/2026-11-30-m25t1-client-assets-theme.md)。
- **Client 投影/输入**：`TableViewState` 由 `TableViewProjection.Project` 只读 `GameSession.State` 生成，单机、局域网、观战与回放共用同一投影入口；`Table.Render` 不引用 Session 类型。
- **网络发现/传输/观战**：`LanDiscoveryResponder`/`LanDiscoveryClient`（`RoomId` 聚合与版本门控）、`ITransport`/`IConnection`/`TcpSessionHost`/`NetworkSessionAdapter`（单宿主线程 `Pump`、256/64 有界队列、重连全量重放与幂等）、`SpectatorDirectory`（0–254 上限、身份盲/全知分流与只读门禁）；详述见 [network.md](subsystems/network.md)。
- **协议/回放**：格式契约在 [specs/protocol.md](specs/protocol.md)、[specs/replay-format.md](specs/replay-format.md) 与 [specs/discovery.md](specs/discovery.md)；Core 里的协议常量是 `CommandVerb`、`AllowedVerbs`、`RequestKind`、`RequestOutcomeKind`、`ProtocolVersion`（3）、`RulesVersion`（7）与 `SyncBatchRecordKind`。

## 扩展点

- **内容**：改 `content/` 文件必须同步 `manifest.json` 与 `contentHash`，加载器按固定清单校验；格式见 [TABLES.md](TABLES.md)。
- **查表**：`TableCatalog.Load` 一次读入 6 个文件，查询按 `(SuitType, key)` 走字典；新增表要改固定清单与加载代码。
- **流程**：新流程写成 `IEnumerator<ActionState>` 协程，通过 `ISyncChannel` 同步权威随机值、揭示与裁决，保证权威与镜像沿同一分支推进。
- **同步原语**：新增同步字段须走 [protocol](specs/protocol.md) 并递增 `ProtocolVersion` 与 `.mjr` 版本号，同步更新 `SyncBatchCodec` 与 `SyncStreamHub` 六流过滤规则。
- **技能**：新技能 = 新 `SkillId` 数值 + `Skill` 子类（`Id`/`Validate`/`Commit`）+ 校验器的张数与分派分支；`SkillId` 是协议常量，加技能等于改协议。
- **触发器**：继承 `Trigger` 实现 `Run` 与 `Priority`；派发由外部代码做，调度器不查触发器。
- **宿主**：`Server/Program.cs` 是控制台入口；`Client/Startup.cs` 是场景根节点，AOT root 见 `Mahjong.Client.csproj`。

## 子系统页

- [core.md](subsystems/core.md)：内容加载、查表、牌与区域模型（含未知牌与就地揭示）、随机与展示排序、技能与校验器。
- [flow.md](subsystems/flow.md)：Action 树、调度器、命令与请求、响应窗口、状态哈希（含公开视图哈希）。
- [scoring.md](subsystems/scoring.md)：计分账本与番种/杠位、轮次驱动、单局结果与排名。
- [bot.md](subsystems/bot.md)：Bot 决策类型、决策顺序、异常边界与确定性。
- [session.md](subsystems/session.md)：同构 `GameSession`、四类 `SyncRecord`、六流中枢、`IPlayerProxy`/`IPresentationSink` 与流程。
- [replay.md](subsystems/replay.md)：v2 回放文件类型、错误分类、写入与读取、同构追帧播放与时钟、路径与命名。
- [rules.md](subsystems/rules.md)：胡牌判定（查表遍历、七对、鬼牌补齐、胡牌张）。
- [client.md](subsystems/client.md)：启动与菜单、10Hz tick 与暂停、视图投影、输入与命令映射、结算层、局域网镜像与命令上行。
- [network.md](subsystems/network.md)：局域网发现、TCP 传输、房主内嵌宿主、重连/托管/幂等、观战与日志标记。
- [server.md](subsystems/server.md)：无头公网服务器、多房间与单端口路由、HTTP Minimal API、回放保留与 JSON Lines 日志。

确定性、并发、AOT 与序列化口径见 [src/AGENTS.md](../src/AGENTS.md)；文档 tier 与门禁见 [docs/AGENTS.md](AGENTS.md)。
