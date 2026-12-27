# Agent Note: 移动端全局悬浮输入条

Status: implemented — 已落地 `MobileInputOverlay` Autoload 并在 4 个业务场景补齐软键盘类型与字段标签

## Problem

在 Android 横屏沉浸模式下，软键盘弹起通常占据半数以上屏幕高度，现有 `RoomList`、`NetworkLobby`、`PublicRoom` 与 `SettingsDialog` 共 13 个 `LineEdit` 都会被输入法遮挡，玩家无法看到输入内容或光标位置。若只靠 `PlaceholderText` 提示字段，输入框有默认值或旧值时也容易混淆正在编辑的字段。

## Decision

在 `src/Mahjong.Client/UI/MobileInputOverlay.cs` 新增全局 `CanvasLayer` Autoload（`Layer = 200`，高于 `SettingsDialog=100` 与 `ConfirmDialog=110`），零侵入接管全项目可编辑 `LineEdit`。仅在移动端（`mobile`/`android`/`ios`）启用，桌面端支持 `--mobile-input` 命令行参数强制开启预览，复用 `res://Theme/MahjongTheme.tres`（`UiFont.Apply`）。在 `_Process` 中轮询 `Viewport.GuiGetFocusOwner()`（避免在 `gui_focus_changed` 回调内同步 `GrabFocus()` 引发 Android 引擎/IME 重入崩溃，同时用全屏透明 `Button.Pressed` 替代 `Control.GuiInput`）；移动端进一步要求软键盘实际弹起（高度达标且已跳过前次关闭残留）才接管打开，因此外接实体键盘不弹软键盘时直接在原框输入不触发浮层。悬浮输入条含常驻字段标题（优先读取 `metadata/input_label`，为空回退 `PlaceholderText`）、内置清空的代理 `LineEdit`（同步 `PlaceholderText`/`MaxLength`/`Secret`/`SecretCharacter`/`VirtualKeyboardType`）、按 `metadata/allow_paste` 显示的剪贴板粘贴按钮（`metadata/paste_mode = "room_code"` 时经 `RoomCodeGenerator.Normalize` 规范化）、密码显隐切换与「完成」按钮。定位复用 `SafeAreaContainer.cs` 的物理像素到逻辑视口换算并避让左右安全区，紧贴软键盘上沿，高度跌破阈值或峰值 35% 持续去抖后自动收起。点「完成」、按回车、点遮罩、按返回键/取消键或检测到键盘收起时，统一按「确认保留」写回目标文本并触发 `TextSubmitted`，不把焦点归还给目标避免循环弹出。同时为 4 个场景的端口/地址/密码输入框补齐 `virtual_keyboard_type`，为 `SettingsDialog.tscn` 补齐 `metadata/input_label`，并为 `SearchCodeInput`/`PublicServerInput`/`ManualIp` 补齐 `metadata/allow_paste`。

## Alternatives considered

- **动态上移弹窗或根容器**：原位编辑视觉自然，但横屏下软键盘常占 50%–65% 高度，弹窗顶到屏幕最上方仍可能被遮挡，且每个场景需单独适配，放弃。
- **Android 原生 `adjustResize` / `adjustPan`**：沉浸全屏游戏下 `adjustResize` 会引发视口尺寸突变与重排闪烁，`adjustPan` 在不同安卓厂商 ROM 上兼容差，放弃。
- **固定停靠顶部而不跟随键盘**：实现最简单且不抖动，但用户明确选择紧贴软键盘上沿跟随、仅在高度异常或越界时兜底顶部，按此落地。
- **区分「确认」与「取消」按钮或按返回键丢弃文本**：增加横屏窄条操作复杂度且容易误触丢字，放弃，统一按「确认保留」处理。

## Consequences

- 全部 13 个现有 `LineEdit` 及后续新增可编辑 `LineEdit` 自动获得防遮挡悬浮编辑与常驻字段标签，业务代码无需改写；`SettingsDialog` 通过 `TextSubmitted` 自动保存。
- `project.godot` 增加 `MobileInputOverlay` Autoload；4 个场景 `.tscn` 仅增加 `virtual_keyboard_type` 与 `metadata/input_label` 属性。
- `docs/subsystems/client.md` §9 同步登记 `UI/MobileInputOverlay.cs`。
- 桌面端默认不启用（仅 `--mobile-input` 强制开启），真机各安卓输入法与 iOS 软键盘高度上报时机、全屏 Extract UI 表现仍需真机验收。
