# Agent Note: 首轮跟庄与翻马鬼牌直接中马

Status: implemented — `ScoreActionType.FollowDiscard = 32768`、`ApplyFirstRoundFollowDiscard`、`GameSession.Flow` 首轮跟庄追踪与鬼牌翻马直接中马（`RulesVersion = 6`）均已落地

## Problem

既有规则存在两处缺口：

- `FollowingTheBanker` 仅覆盖“非庄胡时庄家付赢家 1 分”，未覆盖“首轮四家连续打出同牌种时庄家赔其余三家各 1 分”。
- `SettleWinTail` 翻马映射仅按 `(bankerSeat + (tile.Type.Rank - 1)) % 4` 结算，未将本局鬼牌视作直接中马。

## Decision

1. **首轮跟庄（`ScoreActionType.FollowDiscard = 32768`）**：
   - `ScoreActionType` 使用 `ushort` 第 15 位 `FollowDiscard = 32768`，并入 `ScoreManager.AllActionTypes`（16 位全部定义）。
   - `ScoreManager.ApplyFirstRoundFollowDiscard(bankerSeat, amount)` 校验参数合法后记庄家 `-3 * amount`、其余三座各 `+amount`，并在庄家与本局聚合置位 `FollowDiscard`；`amount == 0` 不写不置位。
   - `GameSession.Flow.RunGameLoop` 每局初始化首轮追踪状态（仅追踪第一轮四手连续弃牌）：任意座暗杠/补杠、弃牌被碰/明杠或打出不同牌种均立即终止追踪；第 4 手弃牌通过响应窗口且无人碰杠时，立即调用 `_scores.ApplyFirstRoundFollowDiscard(bankerSeat, amount: 1)` 并结束追踪。流局按既有 `RollbackRound()` 回滚暂存，不结算。
   - 保留既有 `FollowingTheBanker`（非庄胡结算规则）不变；结算弹窗 `SettlementTagBuilder` 对庄家 `FollowDiscard` 输出 `"被跟庄"` 标签（`Penalty` 色调）。
2. **翻马鬼牌直接中马**：
   - `GameSession.Flow.SettleWinTail` 中 `horseSeat = IsJoker(resolvedHorse) ? winnerSeat : (byte)((bankerSeat + (resolvedHorse.Type.Rank - 1)) % GameState.PlayerCount)`。权威与镜像、翻马面板高亮、结算“中马×N”统计与 `ApplyHorseBonus` 均自动一致；无鬼模式（`JokerMode.None`）不触发。
3. **版本**：`RulesVersion.Value` 从 `5` 升至 `6`，`ProtocolVersion` 保持 `2`，`content/` 与 `contentHash` 不变。

在 [DESIGN](../../../../docs/DESIGN.md) 登记为 **D28**。

## Alternatives considered

- **替换既有 `FollowingTheBanker`**：会改变既有非庄胡结算与金标，用户要求为“新增”，故独立新位 `FollowDiscard` 并保留 `FollowingTheBanker`。
- **首轮跟庄在出牌后即刻调用 `Release` 写总分**：会绕开本局暂存与流局回滚契约，故沿用 `_scores` 暂存，随本局结算统一入账/回滚。
- **翻马鬼牌只在 `ApplyHorseBonus` 分支特殊处理**：会导致 `OnHorseRevealed` 传入错误座位，翻马面板与“中马×N”统计不一致，故直接改 `horseSeat`。

## Consequences

- **代码与版本**：`ScoreActionType.cs`、`ScoreManager.cs`、`RulesVersion.cs`（6）、`GameSession.Flow.cs`、`SettlementViewModels.cs`。
- **兼容性**：`RulesVersion` 升至 `6`，旧回放按版本策略拒收；`20261031.mjr` 已同种子重录（8 局走势与终态哈希不变）。`ProtocolVersion` 保持 `2`。
- **文档**：[DESIGN](../../../../docs/DESIGN.md)、[scoring](../../../../docs/subsystems/scoring.md)。
