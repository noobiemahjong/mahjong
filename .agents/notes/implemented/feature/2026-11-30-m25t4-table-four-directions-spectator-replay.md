# Agent Note: M2.5 T-4 牌桌四朝向渲染与观战回放复用

Status: implemented — 完成 Table 四朝向牌面/标记/头像方位/马牌成品化，以及单机/联机/观战/回放共用桌面与房间 BGM 切换

## Problem

`Table.tscn` 此前使用占位 `Panel+Label` 渲染手牌、副露、弃牌与按钮，缺少 34 种牌四朝向纹理、鬼牌/胡牌/最新弃牌/庄家/离线宽限托管标记、18 头像与中心罗盘计时器，且未承接公共马牌区域、身份盲/全知观战横幅与 `ReplayPlayer` 底部主题控台复用。同时，中途加入的局域网观战者（`SelfSeat == 255`）从 `seq = 1` 回放全量历史帧时，`LanConnection` 默认 16 批交接队列容易在 `Sync(Lobby = Playing)` 到达前溢出失败。

## Decision

1. 扩展表现层投影状态而不改变规则与协议语义：`TableViewState` 补充 `TileView`（`Type`、`IsBack`、`IsWinning`）、`MeldGroupView`、`HandTileView.Type`、`PlayerView`（`AvatarId`、`MeldGroups`、`LastDrawnTileId`、`HasDrawnTile`）以及 `TableViewState`（`HorseTiles`、`LastDiscardTileId`、`CountdownSeconds`、`SpectatorModeLabel`），由 `TableViewProjection`、`EventViewCore`、`LiveView`、`ReplayView` 统一填充。`EventViewCore` 跟踪 `_lastDiscardTileId` 与各座 `_lastDrawnTileId` / `_hasDrawnTile`（`Drew` 置位，出牌/鸣牌/重洗清零，暗牌对手也可据此分离末张背牌）；表现层排序经 `TableViewProjection.OrderForTableDisplay` 在不改 `Mahjong.Core.Rules.HandOrdering` 前提下将鬼牌置于手牌最左侧、普通牌升序、刚摸入牌置于最末尾；同时在 `ClearRound()` 清空 `_horses`、标记和牌 `IsWinning` 摊牌项，并对 `seat >= SeatCount` 越界请求返回空集合。
2. 成品化 `Table.tscn` 与 `Table.cs`：背景使用 `res://content/art/ui/ui_game_room_bg.png` 配合 `MahjongTheme.tres` 与 `SafeAreaContainer`；`TopBar` 左上角 `RoundBadge` 留出左边距（`offset_left = 20, offset_top = 10`）显示剩余局数、中间 `SpectatorBanner`、右上角 `SettingsButton`/`MenuButton`；桌面中心 `CompassDisc`（`139×139`）按原生像素对齐 `Dir0..3` 与中央 `TimerLabel`，旁侧紧邻无多余底框的 `WallBadge`（`ui_num_deck_card.png`）及下方 `HorseZone`；四家 `InfoSlot` 统一为横向 `174×54` 卡片样式（`48×48` 头像 + 名称 + 分数）；手牌、副露与四家弃牌按贴图原始比例紧密排布（玩家 `Player0` 弃牌使用底对齐 `VBoxContainer` 每行 10 张向上生长，其余三家同向向中心生长，左右弃牌按 9 张一列纵向堆积），左右副露与手牌同列紧邻；四家均按补偿容器负间距后的 `DrawGapPixels = 22` 隔开刚摸入牌；删除出牌按钮并统一两次点击同一手牌出牌，`Actions` 仅保留碰杠胡过按钮；选中手牌仅加内框高亮而保持原尺寸与位置，且 `_timerLabel` 在 `Render` 中直接刷新以避免倒计时跳秒重建手牌节点吞掉点击。
3. 统合四模式入口与观战队列：`LocalGame`、`LanGame` 与 `ReplayPlayer` 进入牌桌时切换到 `BgmKind.Room` 并复用 `Table.tscn`；`ReplayPlayer.tscn` 使用底部 `SafeAreaContainer` `Dock`（`PlayPause`、`Speed`、`Back5`、`Forward5`、`PrevRound`、8 局 `RoundSelect` `OptionButton`、`NextRound`、`Exit`、`Progress` `HSlider`、`StatusLine`），通过 `_table.SetBottomInset(108)` 与 `_table.SetActionsVisible(false)` 避让牌桌底边；`NetworkLobby` 允许 `SelfSeat == 255` 观战者调用 `TakeMatch()` 进入 `LanGame`，`LanConnection` 设置 `SpectatorHandoffBatchCapacity = 4096` 承接中途观战历史回放；`Spectator.tscn` 应用主题与大厅背景并保留节点名称。

## Alternatives considered

- 方案 A（未采纳）：为 `ReplayPlayer` 单独维护另一套牌桌节点树。会在 4 方向牌面与标记调整时产生双份维护成本，且不利于 M2.5 T-5 动效层统一接入。
- 方案 B（未采纳）：直接修改 `Mahjong.Core.Rules.HandOrdering` 将鬼牌排在最前。会影响核心层既定契约与单测，在客户端投影层 `OrderForTableDisplay` 完成鬼牌置左更安全且零规则副作用。

## Consequences

- 正面影响：单机对局、局域网对局、局域网观战（`观战（身份盲）` / `全知观战`）与本地 8 局回放（`全景回放`）共享同一 `Table.tscn` 渲染管线与主题资源，为后续 T-5 纯表现层动效提供了统一挂载点。
- 注意事项：当前最新细节调整后的 MCP 实机截图覆盖了 `LocalGame`（1280×720）与 `ReplayPlayer`（1280×720 第 2/8 局第 150 帧，含四家横向信息栏、四家鬼牌置左、玩家多行弃牌向上生长与四家摸牌间距）；`LocalGame` 20:9/3:2、`LanGame` 20:9/3:2 及活局开马/技能按钮弹窗实机帧留待后续联机联调或 T-5 一并补验。
