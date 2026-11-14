# 子系统：Godot 客户端

> 本页写类型、语义与契约；流程见 [architecture](../architecture.md)，决策理由见 [Note 最小闭环](../../.agents/notes/implemented/feature/2026-10-31-godot-minimal-loop.md) 与 [Note 中文 UI](../../.agents/notes/implemented/feature/2026-10-31-client-ui-chinese-text.md)，任务与验收见 [T-6](../milestones/M0.2/T-6-Godot最小闭环.md) 与 [T-2c](../milestones/M2/T-2c-客户端镜像与输入接线.md)。命名空间 `Mahjong.Client`，视图 `Mahjong.Client.View`、输入 `Mahjong.Client.Input`；依赖 `Mahjong.Core` 与 `Mahjong.Session`。

## 1. 启动与场景

- 主场景 `Startup.tscn`（根 `Startup`，`Startup.cs`）：打印 `M0.1 START`；`--smoke` 加载内容与 6 个查表、打印 `CONTENT OK <hex>`/`TABLES OK ...`、30 帧后退出；`--autoplay` 优先于 `--smoke`，不切 UI，四 Bot 会话经 `CreateFourBots`（seed 与 tickRate 见 §2）跑完 8 局，打印 `AUTOPLAY READY` 与 `GAME OK rounds=8` 后退出 0，失败打印 `AUTOPLAY FAILED` 退出 1；普通启动显示主界面 `Menu`（`SingleButton`/`LanButton`/`QuitButton` 即单机游玩/局域网游玩/退出：单机进 `res://LocalGame.tscn`、局域网进 `res://UI/NetworkLobby.tscn`），`--host`/`--join`/`--spectate` 是开发与自动化快捷方式，与菜单共用同一套场景与 `LanUiMode`；启动模式按 `--autoplay`→`--smoke`→`--replay`→`--host`→`--join`→`--spectate`→普通 只取首个命中，其余命中项打一行 stderr 后忽略。
- `LocalGame.tscn` 根 `Control` 挂 `LocalGame.cs`；`Table` 是 `Table.tscn` 实例；`ResultOverlay`（`visible=false`）子节点 `Title`/`Body`（`Label`）与 `ContinueButton`/`RestartButton`/`BackButton`（`Button`）。
- `Table.tscn` 脚本 `View/Table.cs`，可复用、不引用 Session 程序集；节点路径固定（不改名/类型/层级）：`Table` → `Info`（Label）、`Players/Player0..3`（Control，各含 `Name`/`Score`/`Melds`/`BankerMark/Text`/`Discards/List`）、`Hand`（HBoxContainer）、`Actions/Discard|Pong|Kong|Win|Pass`（Button）；全景段 `PanoramaHands`（`VBoxContainer`）与 `Seat1`/`Seat2`/`Seat3`（`Label`）默认隐藏，`Table.Render` 按 `Players[1].HandTiles.Count > 0` 填 `{名称} 手牌：{牌面}`。
- 相对座位方位：Player0 自己（下）、Player1 下家（右）、Player2 对家（上）、Player3 上家（左）；1280×720 固定布局。
- 占位牌面：手牌 `Panel`+`Label`，鬼牌红 2px 边框、选中黄 2px 边框；UI 文案中文，随包终版字体归 M4。

## 2. 会话生命周期与 tick

- `LocalGame._Ready`：首行 `UiFont.Apply(this)`；`ContentPaths.Resolve()` → `ContentCatalog.Load` → `TableCatalog.Load(dir/tables)` → `LocalSessionFactory.CreateSinglePlayer(content, tables, seed, tickRate: 10)` → `session.Start()`；加载失败 `GD.PrintErr` 后 `GetTree().Quit(1)`。
- 字体：`View/UiFont.cs` 的 `UiFont.Apply(Control)` 建 `SystemFont`（候选字体名与系统回退），设 `Theme.DefaultFont`/`DefaultFontSize = 16` 级联子控件与牌面 `Label`；不新增 `.ttf`/`.tres`，默认字体缺 CJK 字形，仍依赖操作系统字体。
- seed：`BaseSeed = 20261031`，新会话 `seed = BaseSeed + restartCount`（从 0 起）。
- tick：`_Process(delta)` 按 10Hz 累加，每满 0.1s 调 `session.Step(session.Tick + 1)`；单帧最多 5 步、超出丢弃累计时间；每步后 `ConsumeEvents` 排空 `DrainEvents(0)`。
- 每帧顺序：清理失效选中（`PruneSelection`）→ 投影 → `ClickRouter.BeginFrame` → `Table.Render` → 登记结算层按钮 → 排空指针 → 推进 tick；首次完整走完该顺序后打印一次 `LOCAL READY`（加载失败早退不打印），作为 AOT 首帧可操作口径。
- 视图每批从 `session.State` 重建，事件只更新 `StatusLine`、结算层与 KONG 复核目标，不重放局面。
- 暂停：`RoundEnded`（本批无 `GameEnded`）暂停 tick 并显示局结算；继续隐藏、恢复，tick 从 `session.Tick + 1` 继续。
- 结束：`GameEnded` 显示整局结算，继续隐藏，重开/返回可见；`_gameOver` 后不 `Step`。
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

- 投影入口 `internal static TableViewProjection.Project(session, content, viewerSeat, selectedTileId, statusLine, enabledActions)` 读 `State` 生成四家/手牌/副露/弃牌快照；按钮启用由 `LocalGame` 传入，投影不读 `ActiveRequests`、不缓存、不重放。
- 相对座位 `(seat - viewerSeat + 4) % 4`，`Players` 下标即相对座位；`Name` 为 你/下家/对家/上家；`ViewerSeat = 0` 仍按公式计算。
- 自己手牌：`HandOrdering.SortedForDisplay(hand.Items, content.Joker)` 定展示序，`HandSlot = Hand.IndexOf(tile)` 回填真实槽位；他人手牌本地投影只给 `HandCount`、`HandTiles` 恒空，回放全景填真牌面。
- `Melds` 按 `Meld` 顺序，每项 Label 为 碰/明杠/暗杠/补杠 + 每张牌标签；`Discards` 按弃牌区顺序。
- 牌面标签：万/筒/条 `1万..9万`/`1筒..9筒`/`1条..9条`、风 东风/南风/西风/北风、箭 红中/发财/白板；未知牌 id 为 `？？`。
- `EnabledActions`：`LocalGame.BuildEnabledActions` 取本座位开放请求的 `Allowed`，经 `MapAllowedActions` 固定顺序输出；响应窗口（`RequestKind.Pong`）的 Kong 位再用 Core `CardAndSkillVerifier` 对最近 `Discarded` 目标牌复核，不通过则移除；无请求为空列表。
- `Table.Render(state, router, onTile, onAction)` 内容变化时刷新 Info/四家/手牌与按钮状态，每次重登记手牌 `Panel` 与未禁用按钮。
- `Info.Text` 两行：首行 `第 {n}/8 局  余牌 {w}  你 {score}`、第二行 `StatusLine`；当前行动者 `Name` 前缀 `"> "`、其他人两个空格；庄家标记 `庄`；按钮 `Disabled` 与 `EnabledActions` 一致（出牌另需已选中），继续仅局结算可见。
- 状态行文案与中文动作提示见 [T-6 §2](../milestones/M0.2/T-6-Godot最小闭环.md)。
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

- 唯一 `GameSession.Submit` 调用点是 `InputRouter.SubmitVerb`；其余 `src/Mahjong.Client/**` 不出现 `.Submit(`。
- 命令构造：`Seq` 单调（从 1）、`ReceivedTick = session.Tick`、`Seat = humanSeat`、`RequestId` 取本座位首个开放请求；Discard → `Slot = handSlot`、`CardId = Hand[handSlot].Id`，其余动词 `Slot = 0`/`CardId = 0`。
- `SubmitVerb`：无开放请求/动词不在 `Allowed`/槽位越界时不 Submit 并返回 false，接受返回 true；被拒打印 `command rejected: <原因>`、保持局面、不重试。
- 手牌点击：出牌可用时，未选中→选中；同牌二次点击→`SubmitDiscard(HandSlot)`；另一张→改选；`出牌` 按钮用选中牌真实槽位，`碰/杠/胡/过` 调 `SubmitVerb(verb, 0)`，可用性只看 `EnabledActions`。
- 鼠标与触摸都喂入；`MousePointerSource` 丢弃 `Device == -1` 的触摸仿真鼠标事件，避免重复触发；键盘不接入。
- 点击路由：两张指针源由 `_UnhandledInput` 推入，每帧 `BeginFrame` → `Render` 重登记 → `Feed` 排空；Down 记起点，Up 命中同一控件才触发一次；结算层按钮在 `Table.Render` 之后登记，命中优先。

## 5. 结算层

- 局结算：`Title = "第 {刚结束局号} 局结束"`（局号取 `RoundStarted`；`State.RoundNo` 是下一局，只用于 Info 首行）；`Body` 为 `流局`/`赢家 {name}`、`动作 {动作名}`、四家 `{NAME} {delta}  总分 {total}`；动作名按 `ScoreActionType` 位集映射为 自摸/七对/暗杠/明杠/补杠/杠上开花/无鬼，空为 `无`；继续/重开/返回可见。
- 整局结算：`Title = "牌局结束"`；`Body` 为四家 `{NAME} {score}` 与 `第1名 {NAME}` 到 `第4名 {NAME}` 名次行；继续隐藏，重开/返回可见；按钮经 `ClickRouter` 登记，不用原生 `Pressed`。
- 新局：`RoundStarted` 到即清 `RoundResult`，宿主按「两个结果都为空」收起 overlay，不让新局号显示旧局分数。

## 6. 接缝与口径

- **Session**：`LocalGame` 持有 `GameSession` 并消费事件流；命令只经 `InputRouter` 提交；不直接改 `State`。
- **AOT**：无反射/动态类型生成/动态 `Enum.Parse` 依赖；场景切换用 `GetTree().ChangeSceneToFile`。
- **状态**：无 `static` 可变状态，每个 `LocalGame` 独占 session/router/view；不读环境变量决定玩法（`MAHJONG_CONTENT_DIR` 归 `ContentPaths`）；本地对局不写盘，`--record` 经 `ReplayWriter`/`FileSink` 写 `.mjr`；观战（255 视角）与主菜单不在本页，回放播放器见 [cookbook](../cookbook/replay.md)。

## 7. 局域网对局

- `LanMatch`：大厅在 `LobbyChanged(Playing)` 用 `Take` 移交已握手连接，只读携带连接/座位/tick 率/内容目录/`Welcome`；`NetworkLobby.Detach` 只退订、不关连接，连接归 `LanMatch.Dispose`。
- `LanConnection`：一条连接的唯一读循环（网络线程）——`Batch` 按本流可见性策略定长解码入队、`Sync` 分发（kind 4 归大厅）、`Ping` 回 `Pong`、`Pong` 只刷新入站计时；队列交接期 16 批、开始排空后 8 批，溢出只保最后一批并置 `NeedsResync` 后按 `desync` 关闭；坏帧按 `protocol-error` 关闭且不写 stderr。
- `EventViewCore`（internal）：逐事件累积四家手牌/副露/弃牌/揭示/分数/座位状态/张数/开放请求；语义非法整条跳过，载荷损坏只计 `SkippedFrameCount`。
- `LiveView`：唯一 `seq` 权威（`LastAppliedSeq`）与 `Ack` 出口，`Build(viewerSeat)` 投影成 `TableViewState`；已应用整批丢弃且不 `Ack`、部分重叠只应用后半、前向跳号照样应用并累计 `SkippedSeqGapCount`；`ApplyHistory` 清空重放后清 `NeedsResync` 且不发 `Ack`；`Build` 只收 0–3 视角，255 抛 `ArgumentOutOfRangeException`。
- `LanGame` 主线程每帧六步：排空批/Sync → `Build`（仅新批或新 Sync 重建）→ `ClickRouter.BeginFrame` → `Table.Render` → 登记结算层按钮 → 排空指针；连接事件在网络线程触发，订阅方 `Callable.From(...).CallDeferred()` 回主线程，tick 路径不加锁、不 await。
- 张数独立于手牌牌面：起算与增减口径见 [protocol §3](../specs/protocol.md#3-命令事件)，`0x14` 按 `MeldKind` 扣减，`0x1B` 只写揭示。

| `MeldKind` | 副露 | `0x14` 手牌扣减 |
|---|---|---|
| `Pong` | 碰 | −2 |
| `KongExposed` | 明杠 | −3 |
| `KongConcealed` | 暗杠 | −4 |
| `KongSupplement` | 补杠 | −1 |

## 8. 命令上行

- 线上 `Command` 21 字节：`requestId i64, clientSeq i64, verb u8, slot u16, cardId u16`，不带 `seat`/`ReceivedTick`；本地 `GameCommand` 是另一套内存结构。
- `requestId` 取本座开放请求的 `RequestId`，无请求不发；`clientSeq` 每连接从 1 单调递增（`NextClientSeq`）。
- 出口唯一：先过 `TableViewProjection.IsAllowed`（服务端已收窄的 `Allowed`），`Discard` 用真实槽位与 `CardId`、其余动词 `slot`/`cardId` 为 0，再 `SendCommandAsync`。
- 同一 `requestId` 只发一次，`RequestClosed` 或请求被替换前禁点；写失败静默，不重试、不预测、不回滚。
