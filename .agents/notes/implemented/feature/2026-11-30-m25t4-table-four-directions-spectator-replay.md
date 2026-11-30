# Agent Note: M2.5 T-4 牌桌四朝向渲染与观战回放复用

Status: implemented — 完成 Table 四朝向牌面/标记/头像方位/马牌成品化，以及单机/联机/观战/回放共用桌面与房间 BGM 切换

## Problem

`Table.tscn` 此前使用占位 `Panel+Label` 渲染手牌、副露、弃牌与按钮，缺少 34 种牌四朝向纹理、鬼牌/胡牌/最新弃牌/庄家/离线宽限托管标记、18 头像与中心罗盘计时器，且未承接公共马牌区域、身份盲/全知观战横幅与 `ReplayPlayer` 底部主题控台复用。同时，中途加入的局域网观战者（`SelfSeat == 255`）从 `seq = 1` 回放全量历史帧时，`LanConnection` 默认 16 批交接队列容易在 `Sync(Lobby = Playing)` 到达前溢出失败。

## Decision

1. 扩展表现层投影状态而不改变规则与协议语义：`TableViewState` 补充 `TileView`（`Type`、`IsBack`、`IsWinning`）、`MeldGroupView`、`HandTileView.Type`、`PlayerView`（`AvatarId`、`MeldGroups`）以及 `TableViewState`（`HorseTiles`、`LastDiscardTileId`、`CountdownSeconds`、`SpectatorModeLabel`），由 `TableViewProjection`、`EventViewCore`、`LiveView`、`ReplayView` 统一填充。`EventViewCore` 跟踪 `_lastDiscardTileId`（被吃碰杠或 `ClearRound()` 清空）、在 `ClearRound()` 清空 `_horses`、标记和牌的 `IsWinning` 摊牌项，并对 `seat >= SeatCount` 越界请求返回空集合，使 `SelfSeat == 255` 观战与回放共享同一套视图模型。
2. 成品化 `Table.tscn` 与 `Table.cs`：背景使用 `res://content/art/ui/ui_game_room_bg.png` 配合 `MahjongTheme.tres` 与 `SafeAreaContainer`；`TopBar` 放置 `Info`、`SpectatorBanner`、`SettingsButton`、`MenuButton`；`CenterCompass` 承接 4 方位亮灯、`TimerLabel`、`RoundBox`（`ui_round_background` 上并列 `ui_num_round` 与 `ui_num_deck_card`）及 `HorseZone`；`Player0..3` 按 4 个相对方位使用对应 `Standing`/`Flat`/`BackStanding`/`BackFlat` 图集、`ui_blanker`、`ui_offline_flag` + `宽/托` 徽标、18 头像、`ui_joker_mask`、`ui_sign_discard` 与 `ui_winning_mark`；`Actions` 的碰杠胡过按钮绑定 `res://content/art/skills/ui_button_skill_{pong,kong,win,pass}.png`，显式设置选中手牌的 `Size`/`Position` 避免 `FullRect` 下偏移错位。
3. 统合四模式入口与观战队列：`LocalGame`、`LanGame` 与 `ReplayPlayer` 进入牌桌时切换到 `BgmKind.Room` 并复用 `Table.tscn`；`ReplayPlayer.tscn` 改用底部 `SafeAreaContainer` `Dock`（`PlayPause`、`Speed`、`Back5`、`Forward5`、`PrevRound`、8 局 `RoundSelect` `OptionButton`、`NextRound`、`Exit`、`Progress` `HSlider`、`StatusLine`），通过 `_table.SetBottomInset(108)` 与 `_table.SetActionsVisible(false)` 避让牌桌底边；`NetworkLobby` 允许 `SelfSeat == 255` 观战者调用 `TakeMatch()` 进入 `LanGame`，`LanConnection` 设置 `SpectatorHandoffBatchCapacity = 4096` 承接中途观战历史回放；`Spectator.tscn` 应用主题与大厅背景并保留节点名称。

## Alternatives considered

- 方案 A（未采纳）：为 `ReplayPlayer` 单独维护另一套牌桌节点树。会在 4 方向牌面与标记调整时产生双份维护成本，且不利于 M2.5 T-5 动效层统一接入。
- 方案 B（未采纳）：在 `EventViewCore` 之外单独写观战回放缓存来回避 `LanConnection` 交接容量限制。增加同步状态分叉，直接配置 `SpectatorHandoffBatchCapacity = 4096` 更简单且不改变现有协议。

## Consequences

- 正面影响：单机对局、局域网对局、局域网观战（`观战（身份盲）` / `全知观战`）与本地 8 局回放（`全景回放`）共享同一 `Table.tscn` 渲染管线与主题资源，为后续 T-5 纯表现层动效提供了统一挂载点。
- 注意事项：当前 MCP 实机截图覆盖了 `LocalGame`（1280×720、2400×1080、3200×2136）、`ReplayPlayer`（1280×720、3200×2136）与 `LanGame` 玩家/身份盲观战/全知观战（1280×720）；`LanGame` 的 20:9/3:2 截图与活局开马/技能按钮弹窗实机帧留待后续补充验证。
