# Agent Note: 静默追帧后由会话桌面提示态重建表现层

Status: implemented — `GameSession` 在表现回调同点维护最近弃牌/摸牌位/补杠待定牌/本局马牌，`LanGame` 追帧完成后据此重建弃牌浮标与局间结算层。

## Problem

断线重连与中途观战新建镜像会话，并经 `MirrorCatchupRunner` 在 `UiDetached` 下从 seq=1 追帧；`DetachablePresentationSink` 在此期间屏蔽全部表现回调（C7 判据要求零误触）。`LanGame` 的弃牌浮标（`_lastDiscardedCardId`）、摸牌分离位（`_lastDrawnTileIds` / `_hasDrawnTile`）、补杠待定牌、马牌与本局结算全部只靠这些回调写入，且 `CompleteReconnect` 先清空它们，所以重连后最后一张弃牌浮标消失、本座摸牌不再分离显示；若停在局间 `RoundContinue` 决策点，结算层不弹出、无法点继续，只能等服务端超时。当前座位头像框（`GameState.CurrentSeat`）与本座询问（`LanUiPlayerProxy` 由会话 `BeginDecision` 驱动）不依赖表现回调，追帧后本就正确。

## Decision

1. `GameSession.TableCues.cs` 暴露只读的 `LastDiscard`、`GetDrawnTile(seat)`、`PendingSupplementKong`、`RoundHorses`，由 `GameSession.Flow` 在对应 `_presentation.On*` 调用旁同点写入；权威与镜像共用同一协程，追帧镜像与在线镜像天然一致。
2. `LanGame.RestoreTableCuesAfterCatchup` 在 `TryCompleteCatchup()` 成功后从会话回填上述 UI 字段；若当前 `ActiveDecision` 为 `RoundContinue`，回填 `RoundResults[^1]`、摊牌手牌与马牌并跳过翻马动画，由 `RefreshResultOverlay` 正常弹出结算层（本座已在 ready 掩码中则直接进入等待态）。
3. 追帧期零表现回调的契约不变。

## Alternatives considered

- **追帧期放行部分表现回调**（只放行簿记类）：破坏 C7「追帧期零误触」判据，且 `LanPresentationSink` 中簿记与音效/动效混写，拆分后仍易误放音效。
- **在 `DetachablePresentationSink` 外挂常开观察者 / Tee sink**：`GameSession.DrainMirrorSeatControls` 依赖 `_presentation is DetachablePresentationSink` 应用服务端 `UiAttachMode`，包一层会让该控制失效；且簿记仍留在 Client，无法在 `Mahjong.Tests` 中对拍。
- **由 `GameState` 推导最近弃牌**：弃牌区不记录时间序，碰/杠后 `CurrentSeat` 跳转，推导规则脆弱。

## Consequences

- `MirrorTableCuesTests` 覆盖：每个决策点权威与全景/观战/四座镜像的提示态一致；静默追帧重建的座位镜像与观战镜像与在线镜像一致且零回调。
- `ReplayView` 拖动/选局同样走静默追帧，其 `PresentationTracker` 尚未改用会话提示态，拖动后弃牌浮标仍可能缺失。
- `LocalGame` 不追帧，继续用表现回调簿记。
