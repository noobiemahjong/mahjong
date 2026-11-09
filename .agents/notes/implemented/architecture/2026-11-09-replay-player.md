# Agent Note: 回放播放器的状态来源与全景可见性

Status: implemented — `ReplayPlayer.tscn`/`ReplayPlayer.cs` 以「静默重放」为唯一状态源，`ReplayView` 只按事件累积、不跑 Flow；四家手牌强制可见。

## Problem

回放要支持「选局/±5 秒/拖动/倍速」任意跳转，同时不能把回放侧变成第二个规则引擎：

- 若回放侧重放 Flow 或用 `GameState` 重建局面，回放与规则就会有两套权威，任何规则改动都可能让旧回放「演错」；且 T-2 的 Body 只有事件、没有 tick/seq（顶层帧序号即虚拟 tick）。
- 若不建快照，任意跳转只能从头累加；而 checkpoint 已明确排除在 M1 之外（T-2 §3 的 `checkpointsCount = 0`）。
- 全景录制不过滤（T-1 §3），播放器必须把「所有手牌」显式呈现，否则与「全景回放」自相矛盾。

## Decision

1. **静默重放是唯一状态源**：任何跳转 = `_view.Reset()` → `_view.ApplyRange(_source.SeekToFrame(target))` → `_clock.MoveTo(target)` → 单次 `Table.Render(_view.Build(), ...)`，不建 checkpoint、不做增量回退（T-3 §4）。
2. **`ReplayView` 只按事件累积**：13 类事件逐行转移手牌/副露/弃牌/总分/局信息，不跑 Flow、不建 `GameState`、不持有 `GameSession`；`Build()` 输出纯视图快照 `TableViewState`（T-3 §3）。载荷非法（长度/UTF-8/名次越界）与补杠缺碰都按损坏处理：逐事件异常边界内跳过、不抛宿主、不追加伪副露（§3/§6）。
3. **全景靠视图扩字段而不是别开渲染路径**：`PlayerView` 末位加 `HandTiles`，本地投影恒空、回放投影填真牌面；`Table` 在 `HandTiles` 非空时渲染 `PanoramaHands` 三行并存亮 `全景回放（含所有手牌）`（T-3 §1/§5）。
4. **时钟不认识帧总数**：`ReplayClock` 只管「帧率 = TickRate × Speed、单次至多 5 帧、暂停不累计」；「末帧按播放先回第 0 帧」由宿主判断后静默重放（CR-M1SPEC-8）。这样 `ReplayClock` 可脱离帧数据单测（T-3 §8）。
5. **状态行单一来源**：拖动预览调 `ReplayView.SetStatusLine`，不拼 `TableViewState`；宿主只在无帧/拒播时写场景 `StatusLine` Label（T-3 §4/§6）。

## Alternatives considered

- **回放侧重放 Flow / 重建 `GameState`**：能得到「权威局面」但引入第二套规则实现与版本耦合；回放文件已按事件完整记录，重放规则只会放大不一致面（弃）。
- **跳转用 checkpoint + 增量回退**：M1 明确不做 checkpoint（T-2 §3），且录制体积与格式复杂度都会上升（弃，M4 再评估）。
- **拖动直接改 `TableViewState.statusLine`**：会与 `ReplayView` 的累积状态行形成两个来源，拖动松手后易残留旧文案（弃）。
- **全景单独做一套牌桌渲染**：与 `Table` 的既有节点/交互面重复，且本地对局不需要（改为 `PlayerView.HandTiles` 扩字段，本地恒空）。

## Consequences

- 回放不依赖规则代码版本以外的任何隐藏状态：同一文件、同一目标帧，重复静默重放得到同一快照（T-2 金标断言 3 的前提）。
- 代价：拖动与选局都是 O(到目标帧的事件数) 重放；8 局 ≈3465 展开帧、`ReplaySource.SeekToFrame` 实测 5–12ms（JIT），AOT 基线归 T-4 §3。
- 拖动中状态行更新会让 `Table.Apply` 重挂手牌 Panel（视觉不跳、内容不变），属实现级余量；若 T-4 性能不达线再改 `Table` 的分段比较。
- 抢杠胡跨手牌移动不产事件，回放侧在该局 `RoundEnded` 前两家手牌各差 1 张（CR-M1SPEC-9，承接 M2）。
