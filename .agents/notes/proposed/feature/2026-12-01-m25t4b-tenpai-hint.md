# Agent Note: M2.5 T-4b 听牌提示（标记、胡牌助手弹框、灯泡按钮）

Status: proposed — 玩家可见的新增功能，规格已写，尚未开工。

## Problem

对局中玩家无法得知「打哪张能听牌、听哪些牌、还剩几张」。设计基线与 M2.5 任务表均未覆盖，成品牌桌缺少这一决策辅助。约束：不改协议与服务端权威；观战与回放不得泄露任何手牌推导；联机客户端没有完整 `GameState`，只有镜像视图。

## Decision

1. 新增 T-4b，规格见 [T-4b 听牌提示](../../../../docs/milestones/M2.5/T-4b-听牌提示.md)；DESIGN 决策表登记 D24。
2. 听牌计算放 Core 纯函数 `TenpaiAnalyzer`，复用 `IWinChecker`；七对听牌通过新增 `IWinChecker.GetSevenPairsWinningTypes` 取得，听牌集合为常规胡与七对的**并集**。
3. 剩余张数 = 4 − 己方可见张数（己方手牌、四家全部副露、四家弃牌）；暗杠为公开声明，他家暗杠同样计 4 张。
4. 单机与联机两条投影路径共用 `TenpaiHintBuilder`，结果经 `TableViewState.Tenpai` 交给 `Table`；弹框显隐属 `Table` 内部状态，不进视图状态。
5. 只对己方生效；观战与回放 `Tenpai` 恒为 `null`。

## Alternatives considered

- **七对与常规胡取先命中者**：七对听牌时漏掉常规胡的听牌，听牌集合不完整；并集是正确口径。
- **客户端直接用 `WinChecker` 全量枚举、不加 Core 层**：判定无法单测，且两条投影路径会各写一份；放弃。
- **服务端下发听牌提示**：违背「客户端只读镜像、不新增协议」，且观战流会多出一类需过滤的帧；放弃。
- **把弹框显隐放进 `TableViewState`**：纯交互状态进视图状态会让回放/联机投影都要关心它；放弃。

## Consequences

- `IWinChecker` 增加一个方法，所有测试替身同批补实现。
- 暗杠组内牌种在单机与联机视图中均为真值，`IsBack` 只影响牌背展示，计数不得用它过滤。
- 视图状态只增字段，既有构造点不变；`Table` 重绘差分追加 `Tenpai?.Signature`。
- 手工验收证据与变异台账登记（已登记、未跑）在实施批次补。
