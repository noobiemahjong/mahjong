# Agent Note: 单轮结束全员公开摊牌、原地翻开与音效停顿

Status: implemented — 胡牌局与流局均向四座公开摊牌，牌桌原地渲染倒牌并播 `card_down` 音效停顿 1.0 秒后进入结算

## Problem

单轮胡牌结束时存在两个视觉与同步缺口：
1. `GameSession.Flow` 仅在流局时为四座公开 `RevealReason.Showdown` 与触发 `OnTilesRevealed`，胡牌（自摸/抢杠）只揭示赢家单座，导致其余三家在结算时仍扣牌不翻开。
2. `Table.Render` 把 `player.RevealedTiles` 单独渲染在 `widgets.Revealed` 容器内，同时仍继续渲染 `widgets.Hand`，导致赢家（及流局时四家）手牌被重复渲染一份；且局末未按展示序排序、未播翻牌音效，也缺少统一的 1.0 秒停顿。

## Decision

1. **会话层全员摊牌**：`GameSession.Flow` 在自摸胡牌、抢杠胡与 `SettleWinTail` 中统一循环 `0..3` 四座执行 `RevealAllHandSlots(..., RevealReason.Showdown, privateViewerSeat: null)` 与 `_presentation.OnTilesRevealed`，与流局口径一致。
2. **原地翻开去重**：`Table.Render` 在 `player.RevealedTiles.Count > 0` 时清空并隐藏 `widgets.Revealed`，在 `widgets.Hand` 原位调用 `ApplyRevealedInHand` 以 `TileSpritePose.Flat` 渲染；本家（相对座 0）清空 `_handWidgets` 与 `_lastSelectedTileId`，赢家末张胡牌保留间隔与 `showWinningMarker: true`。
3. **排序、音效与停顿**：`LocalGame`/`LanGame` 的 `BuildRevealedViews` 复用 `HandOrdering.SortedForDisplay`（赢家末张胡牌保持在末尾）；`OnRoundEnded`（局域网非追帧期）统一播放 `SfxKind.CardDown` 并调用 `RequestPresentationPause(1.0)`，之后再进入翻马面板与结算弹窗。
4. **回放金标同步**：以 `SimpleBotPolicy` 重录 `src/Mahjong.Tests/fixtures/replay/20261031.mjr` 并更新 `ReplayGoldenFixture.ExpandedFrameCount`（3413 → 3446）；`FinalStateHash`、`FrameCount`、`WinnerSeats` 与 `ScoreDeltas` 保持不变。

## Alternatives considered

- **仅在客户端隐藏 `widgets.Hand` 保留 `widgets.Revealed`**：不同朝向的 `Revealed` 容器位置与副露不齐平，容易与副露/弃牌重叠；原地替换 `widgets.Hand` 更贴合真实桌面翻牌动作。
- **胡牌局仅翻开赢家手牌**：不符合用户确认的结算体验（全员摊牌查看牌型），且与流局全员摊牌语义不统一。

## Consequences

- 胡牌局全景同步记录增加非赢家三座的 `RevealReason.Showdown` `CardReveal` 条目（金标 `20261031.mjr` 由 3413 增至 3446）。
- 单机、局域网与观战共用同一套原地翻牌视图；局末全员手牌整齐倒牌展示、播 `card_down.mp3` 并停留 1.0 秒后进入翻马或结算界面。
