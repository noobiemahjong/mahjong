# 子系统：Godot 客户端

> 本页写类型、语义与契约；流程见 [architecture](../architecture.md)，决策理由见 [Note 最小闭环](../../.agents/notes/implemented/feature/2026-10-31-godot-minimal-loop.md)、[Note 中文 UI](../../.agents/notes/implemented/feature/2026-10-31-client-ui-chinese-text.md) 与 [D25 Note](../../.agents/notes/implemented/architecture/2026-12-01-sgs-isomorphic-flow-refactor.md)。命名空间 `Mahjong.Client`，视图 `Mahjong.Client.View`、输入 `Mahjong.Client.Input`、网络 `Mahjong.Client.Network`；依赖 `Mahjong.Core` 与 `Mahjong.Session`。

## 1. 启动与场景

- 主场景 `Startup.tscn`（根 `Startup`，`Startup.cs`）：打印 `M0.1 START`；`--smoke` 加载内容与 6 个查表、打印 `CONTENT OK <hex>`/`TABLES OK ...`、30 帧后退出；`--autoplay` 优先于 `--smoke`，不切 UI，四 Bot 会话经 `LocalSessionFactory.CreateFourBots` 跑完 8 局，打印 `AUTOPLAY READY` 与 `GAME OK rounds=8` 后退出 0，失败打印 `AUTOPLAY FAILED` 退出 1；普通启动显示主界面 `Menu`（单机进 `res://LocalGame.tscn`、局域网进 `res://UI/NetworkLobby.tscn`），`--host`/`--join`/`--spectate` 是开发与自动化快捷方式，与菜单共用同一套场景与 `LanUiMode`；启动模式按 `--autoplay`→`--smoke`→`--replay`→`--host`→`--join`→`--spectate`→普通 只取首个命中，其余命中项打一行 stderr 后忽略。
- `LocalGame.tscn` 根 `Control` 挂 `LocalGame.cs`，子实例含 `Table.tscn`、`UI/RoundResultDialog.tscn` 与 `UI/GameResultDialog.tscn`；`LanGame.tscn` 另挂 `DisconnectOverlay` 承载断线/失步提示。
- `Table.tscn` 脚本 `View/Table.cs`，可复用、不引用 Session 程序集；节点路径固定（不改名/类型/层级）：`Table` → `Info`（Label）、`Players/Player0..3`（Control，各含 `Name`/`Score`/`Melds`/`BankerMark/Text`/`Discards/List`）、`Hand`（HBoxContainer）、`Actions/Discard|Pong|Kong|Win|Pass`（Button）；全景段 `PanoramaHands`（`VBoxContainer`）与 `Seat1`/`Seat2`/`Seat3`（`Label`）默认隐藏，`Table.Render` 按 `Players[1].HandTiles.Count > 0` 填 `{名称} 手牌：{牌面}`。
- 相对座位方位：Player0 自己（下）、Player1 下家（右）、Player2 对家（上）、Player3 上家（左）；视口为 `1280×720` 基准、`canvas_items` + `expand`，由 `UI/SafeAreaContainer.cs` 适配 16:9 / 20:9 / 3:2 三比例安全区。
- 牌面与主题见 [M2.5 T-1 Note](../../.agents/notes/implemented/feature/2026-11-30-m25t1-client-assets-theme.md) 与 [资源映射](../reference/art-mapping.md)；UI 文案中文。
- 互联网联机：`UI/PublicRoom.tscn`（`PublicServerUrl` 探活门控，复用大厅/牌桌与回放），契约见 [server.md](server.md)。

## 2. 单机会话生命周期与 tick

- `LocalGame._Ready`：首行 `UiFont.Apply(this)`；`ContentPaths.Resolve()` → `ContentCatalog.Load` → `TableCatalog.Load(dir/tables)` → `LocalSessionFactory.CreateSinglePlayer(content, tables, seed, tickRate: 10, presentation: ...)` → `session.Start()`；加载失败 `GD.PrintErr` 后 `GetTree().Quit(1)`。
- 主题与字体：`View/UiFont.cs` 加载随包 `res://Theme/MahjongTheme.tres`（字体均来自 `res://content/fonts/`，兜底 `DFYuanW7-GB2312.ttf`）挂到根 `Control` 并级联子控件；不回退系统字体。
- seed：`BaseSeed = 20261031`，新会话 `seed = BaseSeed + restartCount`（从 0 起）。
- tick：`_Process(delta)` 按 10Hz 累加，每满 0.1s 调 `session.Step(session.Tick + 1)`；单帧最多 5 步、超出丢弃累计时间；表现层状态与结算层由 `IPresentationSink` 回调更新。
- 每帧顺序：清理失效选中（`PruneSelection`）→ 投影 → `ClickRouter.BeginFrame` → `Table.Render` → 登记结算层按钮 → 排空指针 → 推进 tick；首次完整走完该顺序后打印一次 `LOCAL READY`（加载失败早退不打印），作为 AOT 首帧可操作口径。
- 暂停：局结算回调暂停 tick 并显示局结算；继续隐藏、恢复，tick 从 `session.Tick + 1` 继续。
- 结束：整局结算回调显示整局结算，继续隐藏，重开/返回可见；`_gameOver` 后不 `Step`。
- 重开：`restartCount++`、新建会话并 `Start()`、清空选中、隐藏结算层、重置累加器；不复用旧会话。
- 返回：`GetTree().Quit()`。
- 单线程：所有 `GameSession` 调用在 `_Ready`/`_Process`/`_UnhandledInput` 内；不加锁、不用 async/Task。

## 3. 视图投影

`View/TableViewState.cs`（命名空间 `Mahjong.Client.View`）：

```csharp
// 签名摘要（省略实现体与 using）。
public readonly record struct TileView(ushort Id, string Label, bool IsJoker);
public sealed record PlayerView(byte Seat, byte RelativeSeat, string Name, short Score, bool IsBanker, bool IsCurrent, int HandCount, IReadOnlyList<TileView> Melds, IReadOnlyList<TileView> Discards, IReadOnlyList<TileView> HandTiles);
public readonly record struct HandTileView(ushort Id, string Label, bool IsJoker, int HandSlot);
public sealed record TableViewState(byte RoundNo, byte ViewerSeat, ushort WallCount, IReadOnlyList<PlayerView> Players, IReadOnlyList<HandTileView> Hand, ushort? SelectedTileId, IReadOnlyList<CommandVerb> EnabledActions, string StatusLine);
```

- 唯一投影入口 `internal static TableViewProjection.Project(GameSession, ContentCatalog, byte viewerSeat, ...)` 与底层 `Project(GameState, Func<byte, SeatState>, ...)`：单机、局域网玩家、身份盲观战、全知观战与全景回放共用同一套投影逻辑，直接只读 `GameSession.State`，不缓存局面、不另维护第二套状态机。
- 相对座位 `(seat - viewerSeat + 4) % 4`（`viewerSeat` 为 0–3 时 `Players` 下标即相对座位；`PanoramaSeat = 255` 时下标即绝对座位且不相对化）；`Name` 默认 你/下家/对家/上家。
- 自己手牌：`HandOrdering.SortedForDisplay(hand.Items, content.Joker)` 定展示序，`HandSlot = Hand.IndexOf(tile)` 回填真实槽位；他座手牌本地投影只给 `HandCount`、`HandTiles` 恒空，全景/全知视角自动投影已揭示真牌面；听牌提示构建（`BuildTenpai`）跳过 `Tile.IsUnknown` 未知牌。
- `Melds` 按 `Meld` 顺序，每项 Label 为 碰/明杠/暗杠/补杠 + 每张牌标签；`Discards` 按弃牌区顺序；未知牌 id 为 `？？`。
- `EnabledActions`：由当前 `GameSession.ActiveDecision` 与本座 `AllowedVerbs` 映射为固定顺序动作列表；无决策点或本座无合法动作时为空列表。
- `Table.Render(state, router, onTile, onAction)` 内容变化时刷新 Info/四家/手牌与按钮状态，每次重登记手牌 `Panel` 与未禁用按钮。
- 交互控件 `MouseFilter = Ignore`；不连接 `Button.Pressed`、不用 `_GuiInput`；点击走 `ClickRouter`。

## 4. 输入

`Input/`（命名空间 `Mahjong.Client.Input`）：

```csharp
// 签名摘要（省略实现体与 using）；Position 为 Vector2。
public enum PointerPhase : byte { Down = 0, Move = 1, Up = 2 }
public readonly record struct PointerEvent(PointerPhase Phase, int Index, Vector2 Position);
public interface IPointerSource
{
    void Push(Godot.InputEvent inputEvent);
    bool TryRead(out PointerEvent pointerEvent);
}
public sealed class MousePointerSource : IPointerSource   // InputEventMouseButton/Motion；Index=按钮号
public sealed class TouchPointerSource : IPointerSource   // InputEventScreenTouch/Drag；Index=手指号
public sealed class ClickRouter
{
    public void Register(Control target, Action onClick);
    public void BeginFrame();
    public void Feed(PointerEvent pointerEvent);
}
public sealed class InputRouter
{
    public InputRouter(GameSession session, byte humanSeat);
    public bool SubmitVerb(CommandVerb verb, int handSlot);
    public bool SubmitDiscard(int handSlot);
}
```

- 单机唯一 `GameSession.Submit` 调用点是 `InputRouter.SubmitVerb`；命令构造 `Seq` 单调（从 1）、`ReceivedTick = session.Tick`、`Seat = humanSeat`、`RequestId = decision.DecisionId`。
- 手牌点击：出牌可用时，未选中→选中；同牌二次点击→`SubmitDiscard(HandSlot)`；另一张→改选；`出牌` 按钮用选中牌真实槽位，`碰/杠/胡/过` 调 `SubmitVerb(verb, 0)`，可用性只看 `EnabledActions`。
- 鼠标与触摸都喂入；`MousePointerSource` 丢弃 `Device == -1` 的触摸仿真鼠标事件，避免重复触发；键盘不接入。
- 点击路由：两张指针源由 `_UnhandledInput` 推入，每帧 `BeginFrame` → `Render` 重登记 → `Feed` 排空；Down 记起点，Up 命中同一控件才触发一次；结算层按钮在 `Table.Render` 之后登记，命中优先。

## 5. 结算层

- 单局结算 `UI/RoundResultDialog.tscn`（`RoundResultDialog.cs`）：羊皮纸卡片 + 顶部横幅（`ui_game_result_win/lose/draw.png`，观战有赢家取 `win`/流局取 `draw`）+ 4 行明细（头像/庄标/`中马×N`/副露/摊牌手牌/胡牌叠 `ui_winning_mark.png`/`num.ttf` 分差与胡标）；流局展手牌隐藏行为与胡标；底部紧凑翻马条；操作区「继续」（`GreenBigButton`）与倒计时（`Lets-go-Digital.TTF`），联机提交 `Pass` 禁点，观战仅留倒计时。
- 终局结算 `UI/GameResultDialog.tscn`（`GameResultDialog.cs`）：第 8 局翻马后直弹；4 张竖板（`ui_end_game_result_positive/negative.png`）按名次降序展头像/昵称/`num.ttf` 总分/第 1 名 `ui_big_winner.png`；底部「返回主界面」（`ui_btn_exit.png` → `res://Startup.tscn`），单机另显「再来一局」（`OrangeBigButton`），联机隐藏。
- `LanGame.tscn` 保留独立 `DisconnectOverlay` 承载断线/失步提示与返回大厅；新局开始时 `RoundResultDialog` 自动收起。

## 6. 接缝与口径

- **Session**：`LocalGame` 持有权威 `GameSession`，`LanGame` 与 `ReplayView` 持有镜像 `GameSession`，全部通过 `TableViewProjection.Project` 投影；不直接改 `State`。
- **AOT**：无反射/动态类型生成/动态 `Enum.Parse` 依赖；场景切换用 `GetTree().ChangeSceneToFile`。
- **状态**：无 `static` 可变状态；不读环境变量决定玩法（`MAHJONG_CONTENT_DIR` 归 `ContentPaths`）；本地对局不写盘，`--record` 经 `ReplayRecorder`/`ReplayWriter` 写 v2 `.mjr`。

## 7. 局域网镜像与观战（`LanGame`）

- `LanMatch`：大厅在 `LobbyChanged(Playing)` 用 `Take` 移交已握手连接，只读携带连接/座位/tick 率/内容目录/`Welcome`；`NetworkLobby.Detach` 只退订、不关连接，连接归 `LanMatch.Dispose`。
- `LanConnection`：一条连接的唯一读循环（网络线程）——按 `SyncBatchCodec.TryReadPayload` 解码 `0x23 SyncBatch` 入队、`Sync` 分发（kind 4 归大厅、kind 2 归座位状态）、`Ping` 回 `Pong`、`Pong` 刷新入站计时；坏帧按 `protocol-error` 关闭且不写 stderr。
- `NetworkSyncChannel`：实现 `IMirrorSyncChannel`，把 `LanConnection` 队列中的 `SyncBatchRecord` 经 `BatchAssembler.FromWireRecord` 转为 `SyncRecord`，严格校验单流连续 `Seq`（1..N）并消费带外 `UiAttachMode`（`seqBase = 0`）静默开关，记录 `LastAppliedSeq` 供节流 `Ack`。
- `LanGame` 用 `LocalSessionFactory.CreateMirror` 装配镜像 `GameSession`（座位视角为本座挂 `LanUiPlayerProxy`、他座挂 `SpectatorNullProxy`；观战视角四座全挂 `SpectatorNullProxy`），主线程每帧由 `MirrorCatchupRunner` 排空 `NetworkSyncChannel` 推进镜像 `GameSession` → `TableViewProjection.Project` → `ClickRouter.BeginFrame` → `Table.Render` → 登记结算层按钮 → 排空指针；UI 倒计时按「批头 `AuthorityTick` + 本地单调时钟增量」估算，逻辑层不读墙钟。

## 8. 局域网命令上行

- 线上 `Command` 21 字节：`requestId i64, clientSeq i64, verb u8, slot u16, cardId u16`，`requestId` 填当前 `ActiveDecision.DecisionId`，`clientSeq` 每连接从 1 单调递增（`NextClientSeq`）。
- 出口唯一：`LanUiPlayerProxy` 在本座有合法 `ActiveDecision` 时开放交互，经 `TableViewProjection.IsAllowed` 门禁后调 `LanConnection.SendCommandAsync`；`Discard` 与补杠 `Kong` 填真实手牌槽位，其余动词 `slot`/`cardId` 为 0。
- 同一 `DecisionId` 只发一次，收到权威 `ActionAnswer` 前禁点；写失败静默，不重试，逻辑层不预测/回滚。
- 延迟补偿：本座出牌上发即播音效，投影暂移牌至牌河末尾；命中权威 `OnDiscarded` 去重音效并扣减停顿至 `max(0.12s, 0.55s-elapsed)`，未命中/换局/断线/追帧静默回退。碰/杠/胡/过上发播轻按音效并隐藏按钮；`Table` 对四家新增弃牌播 150ms 飞牌动画（追帧与发牌跳过）。

## 9. 成品层模块与场景

- `Theme/MahjongTheme.tres`：统一随包主题（4 套字体与 15 张 UI 贴图变体），由 `project.godot` 默认主题与 `UiFont.Apply` 双重绑定。
- `View/TileTextureCatalog.cs`：按 `TileArtPaths` 懒加载缓存四朝向牌面、`avatar01..18.png` 及鬼牌/胡牌/弃牌/任意牌标记。
- `Settings/ClientSettings.cs`：进程级不可变设置快照，经 `user://settings.json` 持久化（音量/开关/语音性别/昵称/18 头像），变动经 `Changed` 事件广播。
- `Audio/AudioManager.cs`（Autoload）：管控 `Master`/`Music`/`SFX` 三条总线，订阅 `ClientSettings.Changed` 同步静音与音量，按 `AudioPaths` 加载 83 轨音频。
- `View/TableAnimationQueue.cs`：纯表现层碰/杠/自摸三层流光特效与音效联动，支持 `FlushImmediate` 快进与 `KillAllTweens` 复位，不阻塞逻辑 tick。
- `View/HorseRevealPanel.cs`：程序化 `canvas_item` 灼烧 Shader 翻马面板，揭开后停留 1.4s 回调进入局间确认。
- `View/TenpaiHintBuilder.cs`：按己方手牌物理 id 集/副露数/鬼牌/阶段缓存听牌分析，每帧只重算剩余张数。
- 成品 UI 场景：`UI/SettingsDialog.tscn`、`UI/LocalReplayPicker.tscn`、`UI/ConnectingOverlay.tscn`、`UI/LobbySeatSlot.tscn`、`UI/LanHost.tscn`、`UI/NetworkLobby.tscn`、`Network/RoomList.tscn`、`Network/RoomRow.tscn`、`UI/Spectator.tscn`、`UI/RoundResultDialog.tscn`、`UI/GameResultDialog.tscn`、`ReplayPlayer.tscn`；交互内容统一包裹 `UI/SafeAreaContainer.cs`。
