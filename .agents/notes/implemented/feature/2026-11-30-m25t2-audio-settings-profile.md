# Agent Note: M2.5 T-2 音频总线、设置持久化与玩家档案

Status: implemented — 设置模型与源生成 JSON 落 `Mahjong.Session/Settings`，音轨路径纯函数落 `Mahjong.Core/Content/AudioPaths.cs`，`AudioManager` 为 Godot Autoload 管控三总线，联机 `Hello` 与单机档案统一读 `ClientSettings.Current`。

## Problem

M2.5 需要跨场景不断 BGM、实时生效且持久化的音量/静音/语音性别设置，以及可自定义的昵称与 18 头像（联机随 `Hello` 同步，单机 0 号座与 Bot 区分）。同时 `Mahjong.Client` 启用 NativeAOT，禁止反射序列化，且设置与音轨路径需在无 Godot 的 xUnit 单测中覆盖。

## Decision

1. `ClientSettingsData` + `ClientSettingsJsonContext`（`[JsonSerializable]`）+ `ClientSettingsStore`（原子 `.tmp` 替换写、缺文件/坏 JSON 回退默认并记日志）放 `Mahjong.Session/Settings/`；`Mahjong.Client/Settings/ClientSettings.cs` 封装 `user://settings.json` 与进程级快照/变更事件。
2. 83 条音轨映射（3 BGM + 6 SFX + 34×2 牌名 + 3×2 技能）放 `Mahjong.Core/Content/AudioPaths.cs`，与 `TileArtPaths` 同源校验牌种，纯函数可单测。
3. `AudioManager` 注册为 `project.godot` Autoload，配 `Audio/default_bus_layout.tres`（`Master` / `Music` / `SFX`），订阅 `ClientSettings.Changed` 即时同步静音与 dB；BGM 同曲不重启、切曲淡入淡出。
4. `UI/SettingsDialog.tscn` + `SettingsDialog.cs` 挂 `MahjongTheme.tres`，通过独立 `CanvasLayer` 作为任意界面顶层模态弹窗，改动即时落盘；`NetworkLobby` 构造 `RoomJoinRequest` 与 `Startup.BuildHeader` 单机座位档案均读 `ClientSettings.Current`（Bot 固定「电脑1–3」与头像 2–4）。

## Alternatives considered

- 用 Godot `ConfigFile`（`.cfg`）存设置：无法在无 Godot 的 `Mahjong.Tests` 直接测读写与容错，放弃。
- 把 `AudioManager` 挂在 `Startup` 节点：场景切换（`ChangeSceneToFile`）会销毁当前根并打断 BGM，改为 Autoload 跨场景常驻。

## Consequences

- 新增设置字段只需扩展 `ClientSettingsData` 与 `Normalize()`，旧 JSON 缺字段时自动取 record 默认值。
- T-3/T-4 可直接调用 `SettingsDialog.Open(this)`、`AudioManager.Instance` 与 `ClientSettings.Current`，无需重复接线。
