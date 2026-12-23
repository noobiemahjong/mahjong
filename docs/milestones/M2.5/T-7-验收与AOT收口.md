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

日期：2026-12-23。

实际改动：

- 三分辨率截图验收（证据位于 `build/evidence/m2.5/`，不入库）：`Startup.tscn` 与 `LocalGame.tscn` 经 Godot MCP（4.7.2-stable）实机运行核验无错误（`LOCAL READY`）；另用 `SubViewport`（`1280×720` 基准、`canvas_items` + `expand`）在 `1280×720`（16:9）、`2400×1080`（20:9）与 `3200×2136`（3:2 平板）保存 6 组界面共 24 张 PNG（`01_startup`、`02_settings`、`03_replay_picker`、`03_network_lobby`、`04_table_local`、`05_round_result`、`05_game_result`、`06_replay_player`，回放夹具 `20261031.mjr` 707 帧），核验无黑边、裁切重叠、占位牌面、默认字体/按钮及缺图洋红。
- 文档收口：新建 [docs/reference/art-mapping.md](../../reference/art-mapping.md) 并在 [docs/reference/README.md](../../reference/README.md) 登记；更新 [docs/subsystems/client.md](../../subsystems/client.md) 移除过时描述并补入成品模块与场景路径；在 [docs/reference/mutation-ledger.md](../../reference/mutation-ledger.md) 登记 `ML-285`…`ML-290`（已登记、未跑）；同步 `tools/doc-gate/doc-budgets.json` 与 `tools/doc-gate/doc-budgets-baseline.txt`（补登 `art-mapping.md` 及 11 篇已入库未登记 `.md`，不含本地未追踪 `CLAUDE.local.md`）。
- AOT 冒烟与打包修复：更新 `tools/aot-smoke/aot-smoke.ps1`（导出前调用 `tools/sync-content.ps1`、校验 `build/windows/content/{art,fonts,audio}` 清单与文件数、`--autoplay` 与 GUI `--local` 采样峰值工作集内存 ≤ 512 MB、GUI 校验 stderr 白名单与零 `ERROR:` 行，收口 `CR-M2T2C-13`）及 `tools/aot-smoke/README.md`；同步修复 `tools/sync-content.ps1` 的 `robocopy /MIR` 缺少 `/XF *.import *.uid` 导致导出前误删 Godot `.import` 的问题。
- Android Release NativeAOT APK（`build/android/Mahjong-aot.apk`）：用户已实机验证通过。

实测 AOT 指标（`pwsh -NoProfile -File tools/aot-smoke/aot-smoke.ps1`）：

- `--smoke` ×3：`CONTENT OK f0042522874b4bfbc57f6658a2c7aa1139020bee5640c07f25873a5dba204e07`；启动中位 **584 ms**（1372 / 583 / 584 ms）。
- `--autoplay` ×3：`GAME OK rounds=8`；就绪中位 **784 ms**，8 局总耗时中位 **796 ms**，峰值内存最大 **270.7 MB**（≤ 512 MB）。
- GUI `--local` ×3：`LOCAL READY`；启动中位 **886 ms**（861 / 886 / 943 ms，≤ 3000 ms），峰值内存最大 **318.9 MB**（≤ 512 MB）。
- `--replay 20261031.mjr` ×3：`REPLAY READY frames=707`；就绪中位 **848 ms**，seek 中位 **2.460 ms**（< 200 ms）。
- 产物断言：`build/windows/content/` 含 `art/`（280 文件 + manifest.json）、`fonts/`（4 + manifest.json）、`audio/`（83 + manifest.json）、`tables/`（6 `.bytes` + `rules.json` + `manifest.json`）；无 `coreclr.dll`/`hostfxr.dll`/`GodotSharp.dll`；扫描 5 个非内容文件（213,906,348 字节）零 `_mcp_game_helper`。

验证与门禁：

- `content/manifest.json` 零改动（`contentHash` 维持 `f0042522874b4bfbc57f6658a2c7aa1139020bee5640c07f25873a5dba204e07`）；范围守门 `src/` 生产代码零 `HttpClient`/`HttpListener` 命中。
- `pwsh -NoProfile -File tools/aot-smoke/aot-smoke.ps1` → 退出码 `0`（`AOT SMOKE OK`）。
- 最终 `dotnet build -warnaserror`、全量 `dotnet test` 与 `doc-gate -Fail` 在收口提交前执行，结果见 [M2.5 master](../M2.5-UI成品化.md#结果收口时补)。
- 变异条目 `ML-285`…`ML-290` 已登记、未跑。
