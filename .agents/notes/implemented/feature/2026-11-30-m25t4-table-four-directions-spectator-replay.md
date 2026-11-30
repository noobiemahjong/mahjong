# Agent Note: M2.5 T-4 牌桌四朝向渲染与观战回放复用

Status: implemented — 完成 Table 四朝向牌面/标记/头像方位/马牌成品化，以及单机/联机/观战/回放共用桌面与房间 BGM 切换

## Problem

`Table.tscn` 此前使用占位 `Panel+Label` 渲染手牌、副露、弃牌与按钮，缺少 34 种牌四朝向纹理、鬼牌/胡牌/最新弃牌/庄家/离线宽限托管标记、18 头像与中心罗盘计时器，且未承接公共马牌区域、身份盲/全知观战横幅与 `ReplayPlayer` 底部主题控台复用。同时，中途加入的局域网观战者（`SelfSeat == 255`）从 `seq = 1` 回放全量历史帧时，`LanConnection` 默认 16 批交接队列容易在 `Sync(Lobby = Playing)` 到达前溢出失败。

## Decision

1. 扩展表现层投影状态而不改变规则与协议语义：`TableViewState` 补充 `TileView`（`Type`、`IsBack`、`IsWinning`）、`MeldGroupView`、`HandTileView.Type`、`PlayerView`（`AvatarId`、`MeldGroups`、`LastDrawnTileId`）以及 `TableViewState`（`HorseTiles`、`LastDiscardTileId`、`CountdownSeconds`、`SpectatorModeLabel`），由 `TableViewProjection`、`EventViewCore`、`LiveView`、`ReplayView` 统一填充。`EventViewCore` 跟踪 `_lastDiscardTileId` 与各座 `_lastDrawnTileId`（`Drew` 记录，出牌/鸣牌/重洗清零），`HandTilesOf` 与 `SelfHandOf` 共用 `HandOrdering` + `TableViewProjection.MoveLastDrawnToEnd` 使四家亮牌在全知观战与全景回放时有序排列并将刚摸入牌置于末尾；同时在 `ClearRound()` 清空 `_horses`、标记和牌 `IsWinning` 摊牌项，并对 `seat >= SeatCount` 越界请求返回空集合。
2. 成品化 `Table.tscn` 与 `Table.cs`：背景使用 `res://content/art/ui/ui_game_room_bg.png` 配合 `MahjongTheme.tres` 与 `SafeAreaContainer`；`TopBar` 左上角显示 `RoundBadge`（`ui_num_round.png` 配合剩余局数）、中间 `SpectatorBanner`、右上角 `SettingsButton`/`MenuButton`；桌面中心 `CompassDisc`（`139×139`）按原生像素对齐 `Dir0..3` 与中央 `TimerLabel`，旁侧紧邻无多余底框的 `WallBadge`（`ui_num_deck_card.png`）及下方 `HorseZone`；手牌、副露与四家弃牌按贴图原始比例紧密排布（上下弃牌 10 列，左右弃牌按 9 张一列纵向堆积），左右副露与手牌同列紧邻；仅当末张牌等于 `LastDrawnTileId` 时插入 `DrawGapPixels` 摸牌间隔；删除出牌按钮并统一单双击选打（单机 `LocalGame` 与联机 `LanGame` 均通过两次点击同一手牌出牌），`Actions` 仅保留碰杠胡过按钮；选中手牌仅加内框高亮而保持原尺寸与位置，且 `_timerLabel` 在 `Render` 中直接刷新以避免倒计时跳秒重建手牌节点吞掉点击。
3. 统合四模式入口与观战队列：`LocalGame`、`LanGame` 与 `ReplayPlayer` 进入牌桌时切换到 `BgmKind.Room` 并复用 `Table.tscn`；`ReplayPlayer.tscn` 使用底部 `SafeAreaContainer` `Dock`（`PlayPause`、`Speed`、`Back5`、`Forward5`、`PrevRound`、8 局 `RoundSelect` `OptionButton`、`NextRound`、`Exit`、`Progress` `HSlider`、`StatusLine`），通过 `_table.SetBottomInset(108)` 与 `_table.SetActionsVisible(false)` 避让牌桌底边；`NetworkLobby` 允许 `SelfSeat == 255` 观战者调用 `TakeMatch()` 进入 `LanGame`，`LanConnection` 设置 `SpectatorHandoffBatchCapacity = 4096` 承接中途观战历史回放；`Spectator.tscn` 应用主题与大厅背景并保留节点名称。

## Alternatives considered

- 方案 A（未采纳）：为 `ReplayPlayer` 单独维护另一套牌桌节点树。会在 4 方向牌面与标记调整时产生双份维护成本，且不利于 M2.5 T-5 动效层统一接入。
- 方案 B（未采纳）：在 `EventViewCore` 之外单独写观战回放缓存来回避 `LanConnection` 交接容量限制。增加同步状态分叉，直接配置 `SpectatorHandoffBatchCapacity = 4096` 更简单且不改变现有协议。

## Consequences

- 正面影响：单机对局、局域网对局、局域网观战（`观战（身份盲）` / `全知观战`）与本地 8 局回放（`全景回放`）共享同一 `Table.tscn` 渲染管线与主题资源，为后续 T-5 纯表现层动效提供了统一挂载点。
- 注意事项：当前布局调整后的 MCP 实机截图覆盖了 `LocalGame`（1280×720含单击选牌/双击出牌与碰牌副露同帧、2400×1080、3200×2136）与 `ReplayPlayer`（1280×720 第 2/8 局四家排序亮牌与左右纵向弃牌）；`LanGame` 20:9/3:2 及双击出牌与活局翻马/技能按钮弹窗实机帧留待后续联机联调或 T-5 一并补验。
