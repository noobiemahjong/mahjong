# 客户端美术、字体与音频映射证据

本页记录 `src/Mahjong.Client/` 各界面与表现层组件对 `content/{art,fonts,audio}/` 的实际引用清单、资源清单统计、复现命令及三分辨率截图验收结论。

## 1. 清单统计与同步命令

`content/` 下美术、字体、音频资源各自维护独立清单，不写入服务端 `content/manifest.json`（`contentHash` 仅覆盖规则、技能、花色、牌定义与 6 个 `.bytes` 查表）。

| 目录 | 清单文件 | 条目数 | 分类明细 |
|---|---|---:|---|
| `content/art/` | `content/art/manifest.json` | 287 | `avatars/` 18、`cards/` 182、`skills/` 15、`ui/` 34、`ui_v2/` 38 |
| `content/audio/` | `content/audio/manifest.json` | 83 | `bgm/` 3（`main_menu.mp3`、`openning.mp3`、`room.mp3`）、`sfx/` 6（`button.mp3`、`card_down.mp3`、`dice.mp3`、`discard.mp3`、`game_deal.mp3`、`select_mahjong.mp3`）、`voice/` 74 |
| `content/fonts/` | `content/fonts/manifest.json` | 4 | `ACGN-SetoPopGB-Flash.ttf`、`DFYuanW7-GB2312.ttf`、`Lets-go-Digital.TTF`、`num.ttf` |

复现命令（同步至 `src/Mahjong.Client/content/`，不改写源清单）：

```powershell
pwsh -NoProfile -File tools/sync-content.ps1
```

资源引用扫描命令（核对本页 §2 映射）：

```powershell
Get-ChildItem src/Mahjong.Client -Recurse -File |
  Where-Object { $_.FullName -notmatch '\\(addons|obj|bin|\.godot|content|android)\\' -and $_.Extension -in '.tscn','.cs','.tres' } |
  Select-String -Pattern 'content/(art|fonts|audio)/[^\s"''\)]+' -AllMatches
```

## 2. 按界面与组件映射

### 2.1 全局主题与通用组件

| 组件/资源 | 路径 | 引用的 `content/` 资源 |
|---|---|---|
| 统一主题 | `src/Mahjong.Client/Theme/MahjongTheme.tres` | `art/ui/`：`ui_alert_bg.png`、`ui_bg_settings.png`、`ui_blue_toggle.png`、`ui_btn_blue_long.png`、`ui_btn_green_big.png`、`ui_btn_orange_big.png`、`ui_btn_yellow_long.png`、`ui_button_blue.png`、`ui_button_yellow.png`、`ui_check_background.png`、`ui_check_mask.png`、`ui_input.png`、`ui_sider_bg.png`、`ui_sider_fill.png`、`ui_toggle_background.png`；`fonts/`：`ACGN-SetoPopGB-Flash.ttf`、`DFYuanW7-GB2312.ttf`、`Lets-go-Digital.TTF`、`num.ttf` |
| 字体与主题加载器 | `src/Mahjong.Client/View/UiFont.cs` | 首选 `res://Theme/MahjongTheme.tres`；兜底 `fonts/DFYuanW7-GB2312.ttf` |
| 牌面/标记/头像目录 | `src/Mahjong.Client/View/TileTextureCatalog.cs` | 经 `TileArtPaths` 按 `res://content/` 懒加载缓存 `art/cards/{0..3}/`（34 牌种四朝向立/倒/背）、`art/avatars/avatar01..18.png` 及标记贴图（`joker`/`winning`/`discard`/`any`/`hand`） |
| 音频总线管理器 | `src/Mahjong.Client/Audio/AudioManager.cs` | 经 `AudioPaths` 按 `res://content/` 懒加载 `audio/bgm/`（3 轨）、`audio/sfx/`（6 轨）、`audio/voice/`（74 轨，按设置性别切换），绑定 `Master`/`Music`/`SFX` 总线 |
| 连接遮罩 | `src/Mahjong.Client/UI/ConnectingOverlay.tscn` | `art/ui/ui_connecting.png`、`art/ui/ui_spinner_overlay.png` |
| 大厅座位卡片 | `src/Mahjong.Client/UI/LobbySeatSlot.tscn` | `art/avatars/avatar01.png`（默认占位，运行时按 `AvatarId` 替换）、`art/ui/ui_avatar_border.png`、`art/ui/ui_blanker.png`、`art/ui/ui_name_bg.png`、`art/ui/ui_tick.png` |

### 2.2 各界面场景映射

| 界面 | 场景与脚本 | 美术资源 | 字体与音频 |
|---|---|---|---|
| 主界面 | `src/Mahjong.Client/Startup.tscn` + `Startup.cs` | `art/ui/ui_game_room_bg.png`、`art/ui/ui_dragon.png`、`art/ui_v2/title_logo.png`、`art/ui_v2/menu_card_{single,lan,internet,replay}.jpg`、`art/ui_v2/menu_card_frame.png`、`art/avatars/avatar01.png`（运行时按档案刷新）、`art/ui/ui_avatar_border.png`、`art/ui/ui_btn_exit.png` | 主题字体；进入播 `bgm/main_menu.mp3`，点击播 `sfx/button.mp3` |
| 设置弹窗 | `src/Mahjong.Client/UI/SettingsDialog.tscn` + `SettingsDialog.cs` | 面板与开关/滑条取自 `MahjongTheme.tres`；`art/ui/ui_btn_dice.png`；18 头像网格经 `TileTextureCatalog.GetAvatar` 加载 `art/avatars/avatar01..18.png` | 主题字体；按钮/开关/骰子播 `sfx/button.mp3`、`sfx/dice.mp3` |
| 本地回放选择 | `src/Mahjong.Client/UI/LocalReplayPicker.tscn` + `LocalReplayPicker.cs` | `art/ui/ui_lobby_bg.jpg`、`art/ui/ui_btn_exit.png`、`art/ui/ui_btn_settings.png` | 主题字体；保持 `bgm/main_menu.mp3`，点击播 `sfx/button.mp3` |
| 局域网房间列表 | `src/Mahjong.Client/Network/RoomList.tscn` + `RoomRow.tscn` | `art/ui/ui_lobby_bg.jpg`、`art/ui/ui_btn_join.png`、`ConnectingOverlay` | 主题字体；保持 `bgm/main_menu.mp3`，点击播 `sfx/button.mp3` |
| 局域网大厅/房主 | `src/Mahjong.Client/UI/NetworkLobby.tscn`、`UI/LanHost.tscn`、`UI/Spectator.tscn` | `art/ui/ui_lobby_bg.jpg`、`art/ui/ui_btn_create_room.png`、`art/ui/ui_btn_exit.png`、`art/ui/ui_btn_settings.png`、`LobbySeatSlot`、`ConnectingOverlay` | 主题字体；保持 `bgm/main_menu.mp3`，点击播 `sfx/button.mp3` |
| 牌桌 | `src/Mahjong.Client/Table.tscn` + `View/Table.cs` | `art/ui/ui_game_room_bg.png`、`art/ui/ui_dragon.png`、`art/ui/ui_btn_menu.png`、`art/ui/ui_btn_settings.png`、`art/ui/ui_btn_tips.png`、`art/ui/ui_indicator_background.png`、`art/ui/ui_indicator_{east,south,west,north}.png`、`art/ui/ui_num_round.png`、`art/ui/ui_num_deck_card.png`、`art/ui/ui_avatar_border.png`、`art/ui/ui_avatar_name_bg.png`、`art/ui/ui_blanker.png`、`art/ui/ui_highlight.png`、`art/ui/ui_offline_flag.png`、`art/ui/ui_score.png`；`art/skills/ui_button_skill_{pong,kong,win,pass}.png`；四朝向牌面与标记经 `TileTextureCatalog` | `fonts/num.ttf`（分数/局数/余牌）、`fonts/Lets-go-Digital.TTF`（倒计时）；进入播 `bgm/room.mp3`，出牌/选牌/发牌播 `sfx/` 与对应 `voice/` |
| 对局动效与翻马 | `View/TableAnimationQueue.cs`、`View/HorseRevealPanel.cs` | `art/skills/ui_Pong.png`、`art/skills/ui_pong_fade.png`、`art/skills/ui_Kong.png`、`art/skills/ui_kong_fade.png`、`art/skills/ui_Self_Drawn.png`、`art/skills/ui_self_drawn_fade.png`、`art/ui/ui_mask.png`；翻马卡背/牌面经 `TileTextureCatalog`，火焰与光粒由程序化 Shader 生成 | 碰/杠/胡同步触发 `voice/` 与 `sfx/` |
| 单局结算弹窗 | `src/Mahjong.Client/UI/RoundResultDialog.tscn` + `RoundResultDialog.cs` | `art/ui/ui_game_result_{win,lose,draw}.png`、`art/ui/ui_avatar_border.png`、`art/ui/ui_game_over_banker.png`；副露/摊牌/马牌经 `TileTextureCatalog`（含 `joker`/`winning` 标记） | `fonts/num.ttf`（分差）、`fonts/Lets-go-Digital.TTF`（倒计时）；点击播 `sfx/button.mp3` |
| 终局大结算弹窗 | `src/Mahjong.Client/UI/GameResultDialog.tscn` + `GameResultDialog.cs` | `art/ui/ui_end_game_result_{positive,negative}.png`、`art/ui/ui_avatar_border.png`、`art/ui/ui_big_winner.png`、`art/ui/ui_btn_exit.png`；头像经 `TileTextureCatalog` | `fonts/num.ttf`（总分）；点击播 `sfx/button.mp3` |
| 回放播放器 | `src/Mahjong.Client/ReplayPlayer.tscn` + `ReplayPlayer.cs` | 复用 `Table.tscn` 牌桌与 `MahjongTheme.tres` 底部控制条 | 复用牌桌字体与 `bgm/room.mp3` |

## 3. 三分辨率截图验收结论

视口缩放配置（`src/Mahjong.Client/project.godot`）：`1280×720` 基准、`canvas_items` + `expand`，交互内容由 `UI/SafeAreaContainer.cs` 依据 `DisplayServer.GetDisplaySafeArea()` 计算安全区边距。

| 分辨率 | 比例 | 逻辑画布 | 证据文件前缀（`build/evidence/m2.5/`，不入库） | 核验结论 |
|---|---|---|---|---|
| `1280×720` | 16:9 桌面 | `1280×720` | `*_1280x720.png` | 全部 6 组界面无占位牌面、默认字体/按钮与缺图洋红，无裁切重叠 |
| `2400×1080` | 20:9 手机 | `1600×720` | `*_2400x1080.png` | 背景铺满无黑边，左右安全区与四座牌桌间距均衡，控制条完整 |
| `3200×2136` | 3:2 平板 | `1280×854` | `*_3200x2136.png` | 背景铺满无黑边，卡片与弹窗居中且上下留白均衡，无元素溢出 |

证据目录 `build/evidence/m2.5/` 涵盖 `01_startup`、`02_settings`、`03_replay_picker`、`03_network_lobby`、`04_table_local`、`05_round_result`、`05_game_result` 与 `06_replay_player`（`--replay src/Mahjong.Tests/fixtures/replay/20261031.mjr`）共 24 张 PNG；另经 Godot MCP 实机运行核验 `Startup.tscn` 与 `LocalGame.tscn`（`LOCAL READY`，0 游戏错误）。
