# T-7 双分辨率验收、art-mapping 与 AOT 打包收口（实施规格）

状态：见任务表
依赖：[T-3](T-3-主界面与局域网大厅.md)、[T-6](T-6-局间确认与结算面板.md)
对应 master：[M2.5](../M2.5-UI成品化.md)
验收：L2（`doc-gate -Fail`）+ L3（AOT 导出与冒烟）+ 全流程三分辨率（16:9 / 20:9 / 3:2 平板）手工截图；C1–C7 全过。

## 1 三分辨率全屏截图验收

通过 Godot MCP `editor_screenshot` 与运行态截图，在 **`1280×720`**（16:9 桌面）、**`2400×1080`**（20:9 手机）与 **`3200×2136`**（3:2 平板）三种分辨率下逐屏核验自适应与安全区，并保存证据到 `build/evidence/m2.5/`（不入库）：

1. 主界面（`Startup.tscn`）：背景铺满、左上角头像/昵称、5 按钮无裁切、版本号可见。
2. 设置弹窗（`UI/SettingsDialog.tscn`）：18 头像网格、滑条/开关/昵称输入完整。
3. 本地回放选择（`UI/LocalReplayPicker.tscn`）与局域网列表/大厅（`RoomList`/`NetworkLobby`/`LanHost`）：列表行、创建面板、4 座头像/房主/准备勾无重叠。
4. 单机与联机牌桌（`Table.tscn`）：四朝向手牌/弃牌/副露/鬼牌/最新弃牌标、中央方位与倒计时、操作按钮、翻马区、观战标识。
5. 单局结算（`RoundResultDialog`）与第 8 局终局大结算（`GameResultDialog`）：胜负标题、大赢家标、摊牌与按钮无溢出。
6. 回放播放器（`ReplayPlayer.tscn`）：成品牌桌 + 底部控制条。

## 2 文档收口

- 新建 `docs/reference/art-mapping.md`：按屏幕列出场景路径、引用的 `content/art/`、`content/fonts/`、`content/audio/` 资源清单与双分辨率验收结论。
- 更新 `docs/subsystems/client.md`：补入 `MahjongTheme`、`TileTextureCatalog`、`ClientSettings`、`AudioManager`、`TableAnimationQueue` 与成品弹窗路径。
- 更新 [M2.5 master](../M2.5-UI成品化.md) `## 结果` 四段（做了什么 / 与计划的差异 / 证据 / 遗留与承接项），更新 [milestones/README.md](../README.md) 将 M2.5 置「已完成」、解锁 M3 为「未开工」。
- 登记 M2.5 新增变异条目至 `docs/reference/mutation-ledger.md`（结果列「未跑」），同步 `doc-budgets.json` 与 baseline。

## 3 AOT 导出与冒烟（L3，收口 `CR-M2T2C-13`）

- 更新 `tools/aot-smoke/aot-smoke.ps1` 与 `tools/aot-smoke/README.md`：
  - 导出前执行 `tools/sync-content.ps1`，确保 `build/windows/content/` 包含 `art/`、`fonts/`、`audio/` 与规则/查表文件。
  - GUI 步适配成品主界面入口（或传参进入单机对局，收口 `CR-M2T2C-13`），校验导出包无缺图、无 `ERROR:`、stderr 仅白名单噪音。
- 实测 AOT 独立 exe 启动时间（目标 ≤ 3s）与连续对局峰值内存（目标 ≤ 512MB），结果写入本页与 M2.5 结果段。

## 4 判据 C1–C7

| 编号 | 判据 |
|---|---|
| C1 | 全部 6 组界面在 `1280×720`、`2400×1080` 与 `3200×2136` 均有截图证据，安全区正确，无占位牌面、默认字体、默认按钮与缺图洋红 |
| C2 | `docs/reference/art-mapping.md` 与 `docs/subsystems/client.md` 落地且与实际资源/路径一致 |
| C3 | `tools/sync-content.ps1` + `tools/aot-smoke/aot-smoke.ps1` 全绿退出 0，导出包包含 `content/{art,fonts,audio}` |
| C4 | AOT 启动 ≤ 3s、对局峰值内存 ≤ 512MB 实测达标并记录 |
| C5 | `content/manifest.json` 服务端 `contentHash` 全程零污染；范围守门无公网/移动端代码 |
| C6 | M2.5 master `## 结果` 与 `milestones/README.md` 收口齐备，M3 解锁 |
| C7 | `dotnet build -warnaserror`、全量 `dotnet test`、`doc-gate -Fail` 全绿 |

## 实施记录

未开工。
