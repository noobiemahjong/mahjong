# Agent Note: M2.5 T-3 主界面、本地回放选择器与局域网大厅成品化

Status: implemented — `Startup.tscn` 成品化 5 入口与安全区布局，`Mahjong.Session/Replay/ReplayListItem.cs` 承载可复用回放列表模型与本地扫描器，`UI/LocalReplayPicker.tscn` 与 `RoomList`/`RoomRow`/`NetworkLobby`/`LanHost` 统一接入 `MahjongTheme.tres`、`ui_lobby_bg.jpg`、连接中遮罩与四座槽位卡片。

## Problem

M2.5 T-3 需要把主界面、本地回放选择与局域网房间列表/大厅从 M2 占位控件升级为成品 UI，同时满足三项约束：1）视口采用 `canvas_items` + `expand` 且交互内容包一层读取 `DisplayServer.GetDisplaySafeArea()` 的安全区容器，适配 16:9（1280×720）、20:9（2400×1080）与 3:2（3200×2136）无黑边裁切重叠；2）`Startup` 命令行优先级（D-M2-54）与既有局域网节点名零回归；3）回放列表行模型 `ReplayListItem` 独立定义，供 M4 T-2 公网回放列表复用同一 UI 壳，且遵守 `Mahjong.Session` 无墙钟/无 `Random.Shared` 架构守卫。

## Decision

1. 在 `project.godot` 启用 `window/stretch/aspect="expand"`，新增通用 `UI/SafeAreaContainer.cs`（读取 `DisplayServer.GetDisplaySafeArea()` 并随 `Viewport.SizeChanged` 动态重算安全区边距；桌面非全屏模式不把任务栏计入窗口内边距）。
2. 主界面 `Startup.tscn` + `Startup.cs` 挂 `MahjongTheme.tres`、背景 `ui_bg_mainmenu.jpg`（`IgnoreSize` + `KeepAspectCovered`），左上角 `ProfileBar` 订阅 `ClientSettings.Changed` 即时刷新头像与昵称，右侧 5 按钮播放 `SfxKind.Button`，进入主界面播放 `BgmKind.MainMenu`；命令行分支优先级保持不变。
3. 回放列表行模型 `ReplayListItem`（用 `long ModifiedAtUnixMs` 替代 `DateTimeOffset` 以满足会话架构守卫）与 `LocalReplayScanner` 落 `Mahjong.Session/Replay/ReplayListItem.cs`，复用 `ReplaySource`/`ReplayReader` 校验 `*.mjr` 并按修改时间倒序返回；`UI/LocalReplayPicker.tscn` 扫描 `user://replays/` 与 `build/replays/`，不兼容条目置灰并显示原因，点击兼容条目进入 `ReplayPlayer.tscn`（`ReplayPlayer` 在 `Startup.ReplayFromPicker` 为真时点退出返回选择器，命令行 `--replay` 仍退出进程）。
4. 新增 `UI/ConnectingOverlay.tscn`（`ui_connecting.png` + 旋转 `ui_spinner_overlay.png`）与 `UI/LobbySeatSlot.tscn`（四座卡片：`avatar01..18` + `ui_avatar_border` + `ui_name_bg` + `ui_blanker` + `ui_tick` + Bot 补位提示）；`RoomList`/`RoomRow`/`NetworkLobby`/`LanHost` 统一套用 `MahjongTheme.tres` 与 `ui_lobby_bg.jpg`，保留全部既有核心节点名，`RoomList.SetEmbeddedMode(true)` 在嵌入 `NetworkLobby` 时隐藏重复背景与外层安全区；同时顺手将 `PlayerNamePool.PickRandom` 的缺省随机源改为 `RandomNumberGenerator.GetInt32`，修复 `SessionAssemblyDependencyTests` 架构守卫。

## Alternatives considered

- 把 `ReplayListItem` 留在 `Mahjong.Client/UI`：无法在无 Godot 的 `Mahjong.Tests` 中单测目录扫描、排序与不兼容原因分类，改落 `Mahjong.Session/Replay/`。
- 在 `ui_btn_create_room.png` / `ui_btn_join.png` 按钮上继续叠加 Godot `Button.Text`：两张贴图本身已烘培「创建房间」「加入房间」文字，叠加会重影，改为仅保留 `TooltipText` 并将 `Text` 置空。

## Consequences

- M4 T-2 公网回放浏览器可直接构造 `IReadOnlyList<ReplayListItem>` 传入 `LocalReplayPicker.Populate`，无需重写列表 UI。
- `SafeAreaContainer` 与 `ConnectingOverlay` 可被 T-4/T-6 的牌桌与结算场景直接复用。
