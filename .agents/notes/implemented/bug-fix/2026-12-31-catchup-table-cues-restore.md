# Agent Note: 静默追帧后由会话桌面提示态重建表现层

Status: implemented — `GameSession` 作为唯一数据源维护最近弃牌/摸牌位/补杠待定牌/本局马牌，`TableViewProjection.Project(GameSession, ...)` 直接投影，`LanGame`/`LocalGame`/`ReplayView` 移除重复的 `IPresentationSink` 簿记。

## Problem

断线重连与中途观战新建镜像会话，并经 `MirrorCatchupRunner` 在 `UiDetached` 下从 seq=1 追帧；`DetachablePresentationSink` 在此期间屏蔽全部表现回调（C7 判据要求零误触）。此前 `LanGame`、`LocalGame`、`ReplayView` 各自把弃牌浮标、摸牌分离位、补杠待定牌、马牌等桌面状态寄存在 `IPresentationSink` 回调里，重连清空或拖动追帧后未被回填，导致最后一张弃牌浮标消失、本座摸牌不再分离显示；若停在局间 `RoundContinue` 决策点，结算层不弹出、无法点继续，只能等服务端超时。当前座位头像框（`GameState.CurrentSeat`）与本座询问（`LanUiPlayerProxy` 由会话 `BeginDecision` 驱动）不依赖表现回调，追帧后本就正确。

## Decision

1. `GameSession.TableCues.cs` 暴露只读的 `LastDiscard`、`GetDrawnTile(seat)`、`PendingSupplementKong`、`RoundHorses`，由 `GameSession.Flow` 与对应 `_presentation.On*` 调用同点写入；权威与镜像共用同一协程，追帧镜像与在线镜像天然一致。
2. `TableViewProjection.Project(GameSession, ...)` 直接从会话读取上述桌面提示态（保留 `optimisticDiscardTileId` 覆盖最近弃牌），并提供 `ProjectHorseViews` / `CountHorseHits` 静态方法；`Project(GameState, ...)` 重载保持不变供纯状态测试场景使用。
3. `LanGame`、`LocalGame`、`ReplayView` 删除重复的桌面提示态字段及 `IPresentationSink` 簿记，使 `IPresentationSink` 回归音效、动效、停顿、状态行等瞬时表现职责；`LanGame.RestoreRoundContinueAfterCatchup` 仅在追帧停于 `RoundContinue` 决策点时补回结算层、摊牌手牌与跳过翻马动画（本座已在 ready 掩码中则直接进入等待态）。
4. 追帧期零表现回调的契约不变。

## Alternatives considered

- **保留双份簿记（仅在追帧结束时从 `GameSession` 回填 `LanGame`）**：同一份状态在 `GameSession.Flow` 与三端 `IPresentationSink` 各自维护，职责混淆且 `ReplayView` 仍未受益。
- **追帧期放行部分表现回调**（只放行簿记类）：破坏 C7「追帧期零误触」判据，且 `LanPresentationSink` 中簿记与音效/动效混写，拆分后仍易误放音效。
- **在 `DetachablePresentationSink` 外挂常开观察者 / Tee sink**：`GameSession.DrainMirrorSeatControls` 依赖 `_presentation is DetachablePresentationSink` 应用服务端 `UiAttachMode`，包一层会让该控制失效；且簿记仍留在 Client，无法在 `Mahjong.Tests` 中对拍。
- **由 `GameState` 推导最近弃牌**：弃牌区不记录时间序，碰/杠后 `CurrentSeat` 跳转，推导规则脆弱。

## Consequences

- `MirrorTableCuesTests` 覆盖：每个决策点权威与全景/观战/四座镜像的提示态一致；静默追帧重建的座位镜像与观战镜像与在线镜像一致且零回调。
- `LanGame`、`LocalGame`、`ReplayView` 统一以 `GameSession` 为唯一数据源，`ReplayView` 拖动/选局追帧同样保留弃牌浮标、摸牌分离位、补杠待定牌与本局马牌。
- `LanGame` 与 `ReplayView` 中的局末摊牌 `_revealedIds` 仍由 `OnTilesRevealed` 维护（`LanGame` 在 `RoundContinue` 追帧时已从 `session.State.Players[seat].Hand` 回填）。
