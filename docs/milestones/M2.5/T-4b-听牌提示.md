# T-4b 听牌提示：打出听牌标记、胡牌助手弹框与灯泡按钮（实施规格）

状态：见任务表
依赖：[T-4](T-4-牌桌四朝向与观战回放.md)
对应 master：[M2.5](../M2.5-UI成品化.md)
验收：L1（`dotnet build Mahjong.sln -warnaserror`、`dotnet test Mahjong.sln` 0 失败）+ Godot MCP 单机/联机运行态截图（1280×720 / 2400×1080 / 3200×2136）；C1–C10 全过。决策理由见 [Note](../../../.agents/notes/implemented/feature/2026-12-01-m25t4b-tenpai-hint.md)。

## 1 玩家看到什么

只对己方生效；观战与回放不出现任何听牌元素。三个元素共用同一份数据：

1. **听牌标记**：轮到己方出牌（手牌 14 张折算）时，若打出某张牌后手牌听牌，该牌上方显示 `ui_sign_hand_card.png`，上下循环浮动（0.5s 往返，纯表现）。
2. **胡牌助手弹框**：选中带标记的牌，弹框列出「打出这张后，摸到哪些牌能自摸」及每种牌当前还剩几张；取消选中、选中无标记牌、出牌后弹框关闭。
3. **灯泡按钮**：己方打出牌后（手牌 13 张折算）若处于听牌，牌桌左侧出现 `ui_btn_tips.png` 按钮；点击切换同一弹框，内容是当前听的牌与实时剩余张数；轮到己方出牌、局结束、听牌消失时按钮隐藏并关闭弹框。

「摸到哪些牌能自摸」= 听牌集合；常规胡与七对取并集。

## 2 听牌计算（Core，纯函数）

新建 `src/Mahjong.Core/Rules/TenpaiAnalyzer.cs`，只依赖 `IWinChecker`，无时钟/随机/状态，同输入同输出：

```csharp
public sealed class TenpaiAnalyzer
{
    public TenpaiAnalyzer(IWinChecker wins);

    /// 13 张折算手牌的听牌集合（常规胡 ∪ 七对），按 TileType.Id 升序、不重复。
    public IReadOnlyList<TileType> GetWaits(IReadOnlyList<Tile> hand, IReadOnlyList<Meld> melds, TileType joker);

    /// 14 张折算手牌：打出每个牌种后的听牌集合；仅含听牌非空的牌种，键为被打出牌种 Id。
    public IReadOnlyDictionary<ushort, IReadOnlyList<TileType>> GetDiscardWaits(
        IReadOnlyList<Tile> hand, IReadOnlyList<Meld> melds, TileType joker);
}
```

规则：

- `GetWaits`：常规胡取 `IWinChecker.GetWinningTypes`；七对仅在 `melds.Count == 0` 且 `hand.Count == 13` 时计算，对 34 个牌种逐一判断「加入后 `IsSevenPairs`」，同牌种已有 4 张的不入集合。两路结果并集后按 Id 升序。
- 七对判定需要逐牌种加牌：在 `IWinChecker`/`WinChecker` 新增 `GetSevenPairsWinningTypes(hand, joker)`（与 `GetWinningTypes` 同口径：非 13 张返回空、鬼牌只补位、同牌种第 5 张排除），所有 `IWinChecker` 测试替身同批补实现。
- 鬼牌自身也是候选：摸到鬼牌能胡则鬼牌牌种计入集合（常规胡路径由 `GetWinningTypes` 已覆盖，七对路径同理）。
- `GetDiscardWaits`：按牌种去重遍历手牌；**鬼牌牌种不作为打出候选**；每个候选从 `hand` 去掉一张该牌种后调用 `GetWaits`；非空才入字典。手牌折算张数不是 14 时返回空字典。
- 集合覆盖全部 34 牌种时视为「任意牌」，展示层据此切换（§4）。

## 3 剩余张数

「剩余」= 该牌种总数 − 己方可见张数，下限 0。总数取每牌种 4 张（与 `WinChecker` 单牌种上限一致）。

可见张数 = 己方手牌 + 四家全部副露 + 四家弃牌。暗杠是公开声明的信息（组内 4 张牌种已知），他家暗杠同样计 4 张；`TileView.IsBack` 只是牌背展示，不影响计数。被碰/杠走的弃牌已从弃牌区移出，不会与副露重复计数；该性质由测试锁定（C3）。

打出候选牌后它会落入弃牌区，因此可见张数在「选中时」与「打出后」一致：弹框里的数字不需要因选中的牌再扣减。

在 `Mahjong.Core` 放纯函数 `VisibleTileCounter`（输入各牌种可见张数数组 → 输出每牌种剩余），便于单测；客户端只负责汇总输入。

## 4 视图状态与组装

`TableViewState.cs` 追加默认值为 `null` 的字段，既有构造点保持兼容：

```csharp
public sealed record TenpaiHint(
    TenpaiPhase Phase,
    IReadOnlyDictionary<ushort, IReadOnlyList<TenpaiWait>> DiscardHints,
    IReadOnlyList<TenpaiWait> Waits,
    int Signature);

public enum TenpaiPhase { Discarding, Waiting }

public readonly record struct TenpaiWait(TileType Type, int Remaining, bool IsJoker);
```

- `TableViewState` 增加 `TenpaiHint? Tenpai = null`。
- `Discarding`：`DiscardHints` 有值、`Waits` 为空；`Waiting`：`Waits` 有值、`DiscardHints` 为空；无听牌时 `Tenpai == null`。
- `Signature`：由 Phase、各 `TenpaiWait.Type.Id` 与 `Remaining` 折算的整数；`Table` 的重绘差分（`SelectedTileId` 比较所在处）追加 `Tenpai?.Signature` 比较。
- `TenpaiWait.IsJoker` 取 `type == 当前鬼牌牌种`。

组装有两条投影路径，各自调用同一个纯函数式构建器 `TenpaiHintBuilder`（`src/Mahjong.Client/View/TenpaiHintBuilder.cs`）：

| 路径 | 入口 | 数据来源 |
|---|---|---|
| 单机 | `TableViewProjection.Project`（`LocalGame`） | `GameState` 己方 `Hand`/`Melds`，四家 `Discards`/`Melds` |
| 联机 | `LiveView.Build`（`LanGame`） | 镜像视图里的己方手牌、四家弃牌与全部副露 |

`TenpaiHintBuilder.Build(IReadOnlyList<Tile> selfHand, IReadOnlyList<Meld> selfMelds, int[] visibleByType, TileType joker, bool selfDiscardTurn, bool inRound)`：

- `inRound == false`（局间/终局/观战/回放）或手牌折算张数不是 13/14 → `null`。
- 折算张数 14 且 `selfDiscardTurn` → `Discarding`；折算张数 13 且不是 `selfDiscardTurn` → `Waiting`；其余 → `null`。
- `selfDiscardTurn` 取「己方开放请求允许 `Discard`」，与 `LocalGame`/`LanGame` 现有 `HasEnabled(CommandVerb.Discard)` 同源。
- 响应请求期（他家刚打出，己方可碰/杠/胡/过）手牌为 13 张折算，按 `Waiting` 展示灯泡，不新增交互。

暗杠组内 4 张牌的 `Type` 在单机与联机视图中均为真牌种（`IsBack` 仅标记前 3 张画牌背），构建器直接按 `Type` 计数；其余不得用 `IsBack` 过滤。

缓存：听牌集合按「己方手牌物理牌 id 序列 + 副露数 + 鬼牌牌种 + Phase」缓存，命中则只重算 `Remaining`；`_Process` 每帧调用不得每帧重跑 `GetDiscardWaits`。

## 5 `Table.tscn` 与 `Table.cs`

保留 `Table.Render(TableViewState, ClickRouter, Action<HandTileView>, Action<CommandVerb>)` 唯一渲染入口；以下为新增节点与行为。

**听牌标记**（`Hand` 区）：

- `Discarding` 阶段，`HandTileView.Type.Id` 命中 `DiscardHints` 的牌，在牌上缘居中叠 `ui_sign_hand_card.png`（`TileTextureCatalog.GetMark("ui_sign_hand_card")`）。
- 浮动用 `Tween` 循环，节点释放时 `Kill`；重绘重建节点时不得叠加多条 Tween。
- 标记不挡点击：`MouseFilter = Ignore`，点击仍由 `ClickRouter` 命中 `HandSlot`。

**弹框 `TenpaiPanel`**（`BoardRoot` 下，位于手牌区正上方水平居中，不压住弃牌区与操作栏）：

- 底板：`ui_tooltip_bg.png` 九宫格；观感不合适时用 `StyleBoxFlat` 圆角面板，不新增素材。
- 标题「胡牌助手」；中部网格每行最多 7 张；底部汇总文案。
- 每格 = 一张己方 `Standing` 牌面（`TileTextureCatalog.GetTile(0, Standing, type)`）+ 右上角圆形余量徽标（数字 `num.ttf`）+ 鬼牌牌种叠 `ui_joker_mask.png`；`Remaining == 0` 时整格灰化（`Modulate` 约 0.52）。
- 汇总文案：`共听{种数}种{张数合计}张牌`。
- 全部 34 牌种命中时只显示一格 `ui_card_any.png` 与文案「任意牌」，网格列数为 1。
- 弹框每次显示前清空重建；`Remaining` 随每帧快照实时更新（他家打牌后数字随之下降）。
- 弹框与格子 `MouseFilter = Ignore`，不拦截手牌点击；点击弹框外不关闭。

**弹框显隐状态**（`Table.cs` 内部，不进 `TableViewState`）：

| 条件 | 弹框 |
|---|---|
| `Discarding` 且 `SelectedTileId` 对应牌种在 `DiscardHints` 中 | 显示该牌种的听牌列表 |
| `Discarding` 且无选中或选中无标记牌 | 隐藏 |
| `Waiting` 且灯泡已点开 | 显示 `Waits` |
| `Waiting` 且灯泡未点开 | 隐藏 |
| `Tenpai == null` | 隐藏，灯泡点开状态复位为关 |

**灯泡按钮 `TipsButton`**（`TextureButton`，`ui_btn_tips.png`，`BoardRoot` 左缘垂直居中偏下，避开 `Player3` 手牌列与 `InfoSlot`）：

- 仅 `Phase == Waiting` 显示；出现时 0.3s 淡入并从屏外左侧滑入，消失时 0.3s 淡出；动画期间不接收点击。
- 点击在「点开/收起」间切换；新一轮 `Waiting` 开始时默认收起。
- 位置挂在 `SafeArea` 内，三分辨率下不被安全区裁切、不遮挡己方副露与手牌。

两次点击出牌（既有）不变：选中带标记牌先出弹框，再次点击同一张出牌，出牌后弹框关闭，随后进入 `Waiting`，灯泡出现。

## 6 判据 C1–C10

| 编号 | 判据 |
|---|---|
| C1 | `TenpaiAnalyzer.GetWaits`：常规听牌、单吊、七对听牌、含鬼牌补位、副露后听牌、同牌种已有 4 张不入集合、鬼牌牌种命中均有断言 |
| C2 | `GetDiscardWaits`：键为被打出牌种；鬼牌牌种不作为候选；14 张以外返回空；打出后不听的牌种不入字典 |
| C3 | `VisibleTileCounter` 与构建器汇总：己方手牌、四家全部副露（含他家暗杠 4 张）、四家弃牌计入；被碰走的弃牌不重复；剩余下限 0 |
| C4 | 听牌集合为常规胡与七对的并集；集合覆盖 34 牌种时 UI 走「任意牌」分支 |
| C5 | `GetSevenPairsWinningTypes` 非 13 张返回空、鬼牌只补位、同牌种第 5 张排除；所有 `IWinChecker` 替身已补实现 |
| C6 | `Discarding` 阶段仅听牌打法的牌显示浮动标记；选中显示弹框，取消/选无标记牌/出牌后弹框关闭；标记不影响点击出牌 |
| C7 | `Waiting` 阶段灯泡出现，点击可开关弹框；轮到己方出牌、局结束、听牌消失时灯泡与弹框消失 |
| C8 | 弹框标题、汇总文案、每行最多 7 张、`Remaining == 0` 灰化、鬼牌角标、实时剩余张数均符合 §5 |
| C9 | 观战（含全知）与回放的 `TableViewState.Tenpai` 恒为 `null`，场景中无标记/灯泡/弹框 |
| C10 | 单机与联机各一局：Godot MCP 在 1280×720、2400×1080、3200×2136 截取「带标记手牌 + 弹框」与「灯泡 + 弹框」共两类证据图，无裁切、无遮挡；`build`/`test`/doc-gate 全绿 |

## 7 测试与文件清单

L1 新增测试（`src/Mahjong.Tests/Rules/`）：`TenpaiAnalyzerTests`、`SevenPairsWaitsTests`、`VisibleTileCounterTests`；构建器因位于客户端程序集，其汇总逻辑以 Core 函数承载并在上述测试覆盖，客户端侧靠 C6–C10 手工证据。

涉及文件：

| 文件 | 动作 |
|---|---|
| `src/Mahjong.Core/Rules/TenpaiAnalyzer.cs`、`VisibleTileCounter.cs` | 新建 |
| `src/Mahjong.Core/Rules/IWinChecker.cs`、`WinChecker.cs` | 追加 `GetSevenPairsWinningTypes` |
| `src/Mahjong.Client/View/TenpaiHintBuilder.cs` | 新建 |
| `src/Mahjong.Client/View/TableViewState.cs` | 追加 `Tenpai`、`TenpaiHint`、`TenpaiPhase`、`TenpaiWait` |
| `src/Mahjong.Client/View/TableViewProjection.cs`、`LiveView.cs` | 调用构建器 |
| `src/Mahjong.Client/View/Table.cs`、`Table.tscn` | 标记、`TenpaiPanel`、`TipsButton`、差分比较 |

不做：同牌种弃牌/副露高亮、自动出牌建议、他家听牌推测、服务端与协议改动、新增美术素材。

变异台账：新增判据对应条目登记进 [变异台账](../../reference/mutation-ledger.md)，写「已登记、未跑」。

## 实施记录

核心规则层完成 `IWinChecker.GetSevenPairsWinningTypes`、`WinChecker.GetSevenPairsWinningTypes`、`TenpaiAnalyzer`、`VisibleTileCounter` 及 4 处 `IWinChecker` 测试替身补齐，并新增 `TenpaiAnalyzerTests`、`SevenPairsWaitsTests`、`VisibleTileCounterTests`（含 `GameState` 碰/明杠/补杠/暗杠计数测试）；客户端完成 `TenpaiHintBuilder`、`TableViewState` 扩展、`TableViewProjection`/`LiveView` 接线及 `LocalGame`/`LanGame` 装配，并在 `Table.cs` 实现立牌浮动听牌标记、`TenpaiPanel`（`StyleBoxFlat`、`num.ttf` 余量徽标、鬼牌角标、7 列网格、34 牌种「任意牌」分支）与 `TipsButton`（0.3s 滑入淡入/淡出），决策记录见 [Agent Note](../../../.agents/notes/implemented/feature/2026-12-01-m25t4b-tenpai-hint.md)。

验证结果：`dotnet build Mahjong.sln -warnaserror` 0 警告 0 错误；`dotnet test Mahjong.sln --no-build` 1692 通过、0 失败、0 跳过；`pwsh -File tools/doc-gate/doc-gate.ps1 -Fail` 通过。Godot MCP 运行态在 `LocalGame` 与 `LanGame`（经主界面创建局域网房开局）实测打出听牌标记、点击出牌后关闭弹框、灯泡滑入及开关弹框，并在 `1280×720`（16:9）、`1600×720`（对应 `2400×1080` 的 20:9 `canvas_items` 逻辑画布）与 `1280×854`（对应 `3200×2136` 的 3:2 `canvas_items` 逻辑画布）截取两类证据图（`Discarding` 标记+弹框、`Waiting` 灯泡+弹框），核验无裁切无遮挡；另打开真实 `.mjr` 回放于 `ReplayPlayer` 确认零听牌元素（C9）。变异条目 `ML-277`..`ML-282` 已登记进 [变异台账](../../reference/mutation-ledger.md)（已登记、未跑）。
