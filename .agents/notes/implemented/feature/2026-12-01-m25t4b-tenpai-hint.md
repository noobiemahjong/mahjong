# Agent Note: M2.5 T-4b 听牌提示（标记、胡牌助手弹框、灯泡按钮）

Status: implemented — 完成听牌纯函数分析、剩余张数计算、单机/联机提示构建与牌桌标记/胡牌助手弹框/灯泡按钮展示

## Problem

对局中玩家无法得知「打哪张能听牌、听哪些牌、还剩几张」。约束是不改协议与服务端权威，观战与回放不泄露任何手牌推导，且联机客户端没有完整 `GameState`、只有镜像视图。

## Decision

1. 规格与决策索引：M2.5 新增 T-4b（[T-4b 听牌提示](../../../../docs/milestones/M2.5/T-4b-听牌提示.md)），DESIGN 决策表登记 D24。
2. 纯函数听牌分析：`src/Mahjong.Core/Rules/TenpaiAnalyzer.cs` 复用 `IWinChecker` 计算听牌集合，七对路径通过 `IWinChecker.GetSevenPairsWinningTypes` 取得，听牌集合取常规胡与七对的**并集**并按 `TileType.Id` 升序去重；`GetDiscardWaits` 按牌种去重遍历且不将鬼牌牌种作为打出候选。
3. 剩余张数口径：`src/Mahjong.Core/Rules/VisibleTileCounter.cs` 按「每牌种总数 4 张 − 己方可见张数（下限 0）」计算；客户端汇总己方手牌、四家全部副露（含他家暗杠 4 张）与四家弃牌。
4. 共享构建器与视图状态：`TenpaiHintBuilder`（`src/Mahjong.Client/View/TenpaiHintBuilder.cs`）按手牌物理牌 id 序列、副露数、鬼牌牌种（含 `IsJokerActive` 区分）与阶段缓存听牌集合，只重算剩余张数；`TableViewProjection.Project` 与 `LiveView.Build` 共用它输出 `TableViewState.Tenpai`。`Table.cs` 在己方立牌上叠 `ui_sign_hand_card.png` 往返浮动标记，在 `BoardRoot` 动态创建 `TenpaiPanel`（`StyleBoxFlat` 面板、`num.ttf` 余量徽标、鬼牌角标、7 列网格、`Remaining == 0` 灰化与 34 牌种「任意牌」分支）与 `TipsButton`（`ui_btn_tips.png`，0.3s 滑入淡入/淡出），并在 `SameContent` 追加 `Tenpai?.Signature` 差分；弹框显隐属 `Table` 内部状态。
5. 隔离边界：只对局中己方生效；观战（`ViewerSeat == 255`）与回放（`ReplayView.Build()`）`Tenpai` 恒为 `null`，`Table.ApplyTenpai` 同时以 `ViewerSeat == byte.MaxValue` 兜底隐藏。

## Alternatives considered

- **七对与常规胡取先命中者**：七对听牌时漏掉常规胡的听牌，听牌集合不完整；并集是正确口径。
- **客户端直接用 `WinChecker` 全量枚举、不加 Core 层**：判定无法单测，且两条投影路径会各写一份；放弃。
- **服务端下发听牌提示**：违背「客户端只读镜像、不新增协议」，且观战流会多出一类需过滤的帧；放弃。
- **把弹框显隐放进 `TableViewState`**：纯交互状态进视图状态会让回放/联机投影都要关心它；放弃。

## Consequences

- `IWinChecker` 增加 `GetSevenPairsWinningTypes`，所有测试替身（`BotTestSupport`、`SimpleBotPolicyDecisionTests`、`RoundTestSupport`、`SelfDrawnSkillTests`）同批补齐实现。
- 暗杠组内牌种在单机与联机视图中均为真值，`IsBack` 只影响牌背展示，计数不得用它过滤。
- 视图状态只增可空默认字段，既有构造点保持兼容；`Table` 重绘差分追加 `Tenpai?.Signature`。
- 变异条目（`ML-277`..`ML-282`）已登记在 [变异台账](../../../../docs/reference/mutation-ledger.md)（状态未跑），客户端 UI 逻辑通过 Godot MCP 单机/联机运行态与三分辨率比例实测验证。
