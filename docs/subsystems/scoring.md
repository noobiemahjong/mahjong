# 子系统：计分与轮次

> 本页只写类型、语义与契约；流程见 [architecture](../architecture.md)，决策理由见 [Note](../../.agents/notes/implemented/feature/2026-10-30-scoring-and-round-controller.md)，任务口径与验收见 [T-3](../milestones/M0.2/T-3-计分与轮次.md)。命名空间 `Mahjong.Core.Rules`，不引用 Godot/网络/时钟。

## 1. 计分账本

- `ScoreManager` 分「暂存 `RoundDelta` / 总分 `TotalScores`」（各 4 个 `short`）；`RoundActionType` 聚合本局番种与杠位，`SeatActionTypes` 为长度 4 只读视图，按归属记赢家/杠家/承包者标记。
- 状态转移：`Release()` 并入暂存并清零；`RollbackRound()` 撤回暂存。流局先撤回再并入，净 0。
- 单次动作先校验再写入，失败不改状态；`Release`/`RollbackRound` 幂等。
- `RoundDelta`/`TotalScores` 为长度 4 实时只读视图，写入抛 `NotSupportedException`。
- `RoundActionType`/`SeatActionTypes` 只读，`Release`/`RollbackRound` 后归 `None`。
- 金额上界：常规自摸单座最多 +24、十三幺 +156、杠 +6；`short` 无溢出保护。
- 实例非线程安全；座位固定 4 个。

## 2. 番种与杠位位集

`ScoreActionType : ushort` 是 `[Flags]` 位集，数值参与回放与协议编码，已发布后不得改动。

| 成员 | 值 | 语义 |
|---|---|---|
| `None` | 0 | 无番种：纯金额调整，不计入任何番种或杠位 |
| `SelfDrawn` | 1 | 自摸；七对自摸与杠上开花自摸同样置位 |
| `SevenPairs` | 2 | 七对 |
| `ConcealedKong` | 4 | 暗杠 |
| `ExposedKong` | 8 | 明杠 |
| `KongSupplement` | 16 | 补杠 |
| `KongUpFlower` | 32 | 杠上开花 |
| `NoJoker` | 64 | 无鬼牌自摸 |
| `DealerStreak` | 128 | 连庄奖励 |
| `FollowingTheBanker` | 256 | 破庄（非庄胡时庄家付赢家） |
| `HorseWinner` | 512 | 中马 |
| `RobbingTheKong` | 1024 | 抢杠 |
| `RobbingTheKongPayForEveryone` | 2048 | 抢杠包三家 |
| `KongUpFlowerPayForEveryone` | 4096 | 杠上开花包三家 |
| `TwelveCardsConceded` | 8192 | 12 张落地承包 |
| `ThirteenOrphans` | 16384 | 十三幺（国士无双） |
| `FollowDiscard` | 32768 | 首轮跟庄（四家连打同牌，庄家赔三家） |

- `AllActionTypes` 为上表非 `None` 16 位并集（`ushort` 全部定义）；具名入口不做掩码校验。
- 一位规则两侧同置；二位规则正位进赢家、负位进 payer；杠上开花赢家笔置 `SelfDrawn | KongUpFlower`；`RoundActionType` 取并集。
- `KongActions` 为三杠位并集，仅服务七对/杠上开花组合校验。
- 金额与 payer 的唯一家是 [T-1 §2](../milestones/M0.3/T-1-规则表与数值定稿.md#2-支付与叠加口径)，位值总表见 [T-1 §4](../milestones/M0.3/T-1-规则表与数值定稿.md#4-事件协议回放字段总表)。

## 3. 自摸与杠

`ApplySelfDrawn(winnerSeat, hasJoker, sevenPairs, kongUpFlower)` 每份 `per = (hasJoker ? 2 : 4) * (sevenPairs ? 2 : 1) * (kongUpFlower ? 2 : 1)`，赢家 `+3*per`、其余三家各 `-per`。

| 条件 | per | 赢家 | 其余每家 |
|---|---|---|---|
| 无鬼 | 4 | +12 | -4 |
| 有鬼 | 2 | +6 | -2 |
| 七对、无鬼 | 8 | +24 | -8 |
| 七对、有鬼 | 4 | +12 | -4 |
| 杠上开花、无鬼 | 8 | +24 | -8 |
| 杠上开花、有鬼 | 4 | +12 | -4 |

- 标记：`SelfDrawn` 恒置；`hasJoker == false` 置 `NoJoker`；`sevenPairs` 置 `SevenPairs`；`kongUpFlower` 置 `KongUpFlower`。
- 不可组合校验（全部校验先于写暂存，违反抛 `InvalidOperationException` 且状态不变）：七对与杠上开花同局；七对而本局已有任一杠位；杠上开花而本局尚无杠位。
- `winnerSeat >= 4` 抛 `ArgumentOutOfRangeException`，状态不变。

`ApplyKong(seat, kind, sourceSeat = Meld.NoTargetSeat)` 三种杠：

| kind | 杠家 | 其余 | 标记 | sourceSeat |
|---|---|---|---|---|
| `MeldKind.KongExposed` | +3 | 放杠者 -3 | `ExposedKong` | 0–3 且 ≠ `seat` |
| `MeldKind.KongConcealed` | +6 | 其余各 -2 | `ConcealedKong` | 必须 `Meld.NoTargetSeat`（255） |
| `MeldKind.KongSupplement` | +3 | 其余各 -1 | `KongSupplement` | 必须 `Meld.NoTargetSeat`（255） |

- 三类杠单次四座 delta 之和为 0；`seat >= 4`、`kind` 不是三种杠（含 `Pong` 与未定义值）抛 `ArgumentOutOfRangeException`；`sourceSeat` 不符抛 `ArgumentException`；失败状态不变。

## 4. 轮次驱动

- `RoundController(IWinChecker wins, IRandomSource rng, TileType joker = default)`：`wins`/`rng` 为 null 抛 `ArgumentNullException`；内部用同一对 `wins`+`joker` 构造 `CardAndSkillVerifier`；`joker` 整场不变，`default(TileType)` 表示无鬼。
- 公开面：`TotalRounds = 8`、`RoundNo`（下一次 `RunRound` 的局号 1–8；9 表示 8 局已打完）、`BankerSeat`、`IsGameOver`（`RoundNo > 8`）、`Scores`（控制器独占的账本）、`RunRound(GameState, IReadOnlyList<RoundCommand>)`、`Rank()`。
- 起庄：第 1 局在 `RunRound` 开始时用 `(byte)(rng.NextUInt() % 4)` 抽取，构造不消耗 RNG；之后由轮换规则决定。`RunRound` 之前的 `BankerSeat` 是占位 0。
- 每局开工：`state.RoundNo = RoundNo` → `state.Deal(rng, BankerSeat)`（`Wall` 84、四家 13、`CurrentSeat = 庄家`、仅庄家 `IsBanker`）→ 庄家 `DrawFromWall`（手牌 14、`Wall` 83）。
- 回合循环：当前座位 = `state.CurrentSeat`；按序消费 `commands`。`Seat` 不等于当前座位抛 `ArgumentException`，`Kind` 未定义抛 `ArgumentOutOfRangeException`，都不应用该命令；本局结束（自摸或流局）后，其后剩余命令不再消费。
- 出牌命令：槽位越界或 `CardAndSkillVerifier.Verify(state, player, skill: null, card, targetCard: null)` 返回 false 抛 `InvalidOperationException`（不应用）；成功后走 `state.Discard(seat, slot)`。
- 自摸命令：按 十三幺 → 七对 → 常规胡 判定；均假抛 `InvalidOperationException`。十三幺调 `ApplyThirteenOrphansSelfDrawn`，其余调 `ApplySelfDrawn(seat, hasJoker, sevenPairs, false)`，再 `Release`、写回镜像、庄家置赢家、局号加一。
- 命令耗尽：当前手牌中第一个非鬼牌槽位确定性出牌；手牌全是鬼牌抛 `InvalidOperationException`。该默认策略只服务无会话的测试与模拟，不是 T-5 的真实玩家策略。
- 每次出牌后下家从墙头摸牌；摸牌前 `Wall.Count == 0` 即流局：`RollbackRound` + `Release`（净 0）、写回镜像、庄家不变、局号加一，返回 `WinnerSeat = 255`、`ActionType = None`、`ScoreDelta` 全 0。流局在下家摸牌与座位交接之前返回：`CurrentSeat` 仍是最后出牌者，`PlayerState.IsBanker` 仍是本局 `Deal` 写入的庄家。
- 写回：每局正常结束（含流局）把 `Scores.TotalScores` 逐座写进 `state.Players[i].Score`；唯一权威是 `Scores`，`PlayerState.Score` 只是镜像，保证 `StateHash` 反映总分。
- 异常边界：`ArgumentException` 表示调用方脚本非法，`InvalidOperationException` 表示当前局面下动作非法；单条命令/单步原子，失败步不应用，`RunRound` 不保证整局事务性。8 局已打完再调用抛 `InvalidOperationException` 且不改局面。
- 确定性：同 seed + 同脚本两次 8 局，最终 `StateHash` 与 `TotalScores` 一致。

## 5. 命令与单局结果

- `RoundCommandKind : byte` 取 `Discard = 1`、`Win = 2`，数值是脚本与回放编码的一部分。
- `RoundCommand(byte Seat, RoundCommandKind Kind, int Slot = 0)` 是 `readonly record struct`，只承载数据、不做合法性校验；`RoundCommand.Discard(seat, slot)` 与 `RoundCommand.Win(seat)` 是工厂。
- `RoundResult`：`NoWinnerSeat = 255`、`RoundNo`、`BankerSeat`（轮换前）、`WinnerSeat`、`IsDraw`、`ActionType`、`SeatActionTypes`（长度 4 只读，缺省全 `None`）、`ScoreDelta`（`Release` 前）、`TotalScores`（`Release` 后），构造时复制快照；构造器 public。

## 6. 庄家轮换与排名

- 赢家非庄 → 下一局 `BankerSeat = 赢家`；赢家为庄 → 不变；流局 → 不变。
- `Rank()` 返回长度 4 的座位列表：`TotalScores` 降序、同分座位号升序；纯函数，随时可调，不要求 8 局已打完。

## 7. 与 T-5 的接缝

- `RoundResult` 构造器公开：会话在 `Release` 之后用 `RoundResult` 构造 `RoundEnded` payload（`winnerSeat`/`scoreDelta`/`actionType`）；`RoundRanking.Rank` 是终局名次唯一实现，`RoundController.Rank` 委托同一实现。
- `ApplySevenPairsSelfDrawn(winnerSeat, hasJoker)` 只结算七对：每家付 `(hasJoker ? 2 : 4) * 2`、赢家收三份，置位 `SelfDrawn | SevenPairs`（无鬼再置 `NoJoker`），不检查本局其他座位的杠位。
- `ApplyFirstRoundFollowDiscard(bankerSeat, amount)`：庄家 `-3*amount`、其余三座 `+amount`，置 `FollowDiscard`（记庄家与聚合）；`amount=0` 不置位。
- `ApplyThirteenOrphansSelfDrawn(winnerSeat, hasJoker)`：每家付 `(hasJoker ? 2 : 4) * 13`（有鬼 26/+78，无鬼 52/+156），置 `SelfDrawn | ThirteenOrphans`（无鬼加 `NoJoker`），不查他家杠位。
- `ApplyRobbingKong` 支持可选参数 `thirteenOrphans = false`：抢杠十三幺按 13 倍基分由被抢杠者包三家，置 `RobbingTheKong | ThirteenOrphans`（不置 `SelfDrawn`/`NoJoker`）。
- 杠分：会话在杠 `Commit` 之后调 `ApplyKong(seat, kind, sourceSeat)`；`kongUpFlower` 精确口径是「赢家本回合最近一次摸牌来自明杠补牌」，最近摸牌来源由会话按四值枚举 `DrawSource`（普通/明杠补/补杠补/暗杠补）跟踪，不使用局内杠位聚合（其他家的杠不算），七对恒不适用。
- 结算顺序：会话先取样 `RoundDelta` 与 `RoundActionType` → `Release` → 写回 `PlayerState.Score` 镜像 → 构造 `RoundResult` → 产 `RoundEnded`；流局 `RollbackRound` + `Release` 后同样写回镜像。
- T-3 的 `RunRound` 不产生杠、自摸恒传 `kongUpFlower: false`；真实会话用单根协程、响应窗口与请求/超时，不复用 `RunRound` 的脚本命令与默认出牌。
