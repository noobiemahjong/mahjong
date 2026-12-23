# Agent Note: 十三幺胡牌与 13 倍计分

Status: implemented — `WinChecker` 十三幺判定与听牌、`SkillId.SelfDrawnWith13Orphans = 5`、`ScoreActionType.ThirteenOrphans = 16384`、13 倍自摸与抢杠结算及 `RulesVersion = 5` 已落地

## Problem

既有规则引擎只支持常规胡（4 面子 + 1 将）与七对（2 倍），不支持十三幺（国士无双）胡牌、听牌与计分结算。

## Decision

1. **胡牌判定与听牌**：`IWinChecker` 新增 `IsThirteenOrphans(hand, joker)` 与 `GetThirteenOrphansWinningTypes(hand, joker)`；`WinChecker` 按 13 种幺九牌（1/9 万筒条、东南西北、中发白）判定——手牌恰 14 张、剔除鬼牌后不含非幺九牌、任一幺九至多 2 张且至多 1 对，鬼牌补齐缺失幺九与将，副露不参与。`TenpaiAnalyzer.GetWaits` 与 `TableBotPolicy` 在 0 副露 13 张时并入十三幺听牌。
2. **技能与优先级**：`SkillId` 新增 `SelfDrawnWith13Orphans = 5`，`content/skills.json` 与 `ContentCatalog.ExpectedSkills` 同步追加，`content/manifest.json` 重算（`contentHash = f0042522874b4bfbc57f6658a2c7aa1139020bee5640c07f25873a5dba204e07`）并同步至 `src/Mahjong.Client/content/`。`SelfDrawnSkill.Validate` 排除十三幺与七对；流程、Bot 与代理均按 十三幺 → 七对 → 常规胡 顺序判定。
3. **13 倍计分与版本**：`ScoreActionType` 新增 `ThirteenOrphans = 16384`（`ushort` 第 14 位），`ScoreManager.AllActionTypes` 并入该位；新增 `ApplyThirteenOrphansSelfDrawn(winnerSeat, hasJoker)`，每份为 `(hasJoker ? 2 : 4) * 13`（有鬼 26 / 赢家 +78，无鬼 52 / 赢家 +156），置位 `SelfDrawn | ThirteenOrphans`（无鬼加 `NoJoker`），不检查他家杠位。`ApplyRobbingKong` 增加可选参数 `thirteenOrphans = false`，抢杠十三幺按 `BaseScorePer`（13 倍）由被抢杠者包三家，置 `ThirteenOrphans` 且不置 `SelfDrawn`/`NoJoker`。`RulesVersion.Value` 升至 `5`，`ProtocolVersion` 保持 `2`。结算标签 `SettlementTagBuilder` 输出 `"十三幺"`（`Win` 色调）。

在 [DESIGN](../../../../docs/DESIGN.md) 登记为 **D27**。

## Alternatives considered

- **将十三幺折入 `IsWin` 或 `SelfDrawnSkill`**：无法区分倍率、旗标与优先级，也影响既有常规胡金标，放弃。
- **把 13 倍做成可配置 JSON 字段**：用户明确要求固定 13 倍，保持实现简洁，未扩大 `rules.json` schema。
- **禁止鬼牌参与十三幺**：本项目其他胡牌口径（常规胡、七对）均统一由鬼牌万能补位，保持规则一致，放弃。

## Consequences

- **代码与内容**：`IWinChecker`、`WinChecker`、`SkillId`、`SelfDrawnWith13OrphansSkill`、`SelfDrawnSkill`、`CardAndSkillVerifier`、`TenpaiAnalyzer`、`ScoreActionType`、`ScoreManager`、`RoundController`、`BotContext`、`SimpleBotPolicy`、`TableBotPolicy`、`RulesVersion`（5）、`ContentCatalog`、`content/skills.json`、`content/manifest.json`、`GameSession.Flow`、`PlayerProxies`、`LanUiPlayerProxy`、`SettlementViewModels`。
- **兼容性**：`RulesVersion` 升至 5，`contentHash` 更新，旧规则回放与握手按版本策略拒收；金标夹具 `20261031.mjr` 需同种子重录。`ProtocolVersion` 保持 2。
- **文档**：[DESIGN](../../../../docs/DESIGN.md)、[rules](../../../../docs/subsystems/rules.md)、[scoring](../../../../docs/subsystems/scoring.md)。
