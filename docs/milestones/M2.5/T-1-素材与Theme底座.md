# T-1 素材入库、同步脚本与 Theme 底座（实施规格）

状态：见任务表
依赖：[M2 收口](../M2-局域网.md)
对应 master：[M2.5](../M2.5-UI成品化.md)
验收：L1（路径与清单单测全绿）+ L2（`doc-gate` 0 errors）+ Godot MCP 打开并核验 `MahjongTheme.tres`；C1–C6 全过。

## 1 只读素材复制与清单边界

旧 Unity 项目 `E:\learn\com.loveme.mahjong\Assets` 严格只读，按类别一次性复制到本仓 `content/` 下三个客户端专属目录；**严禁写入 `content/manifest.json`（服务端 `contentHash` 唯一来源，不加载美术/字体/音频）**。

| 目标目录 | 来源（相对旧项目 `Assets/`） | 数量 | 清单文件 |
|---|---|---|---|
| `content/art/cards/{0,1,2,3}/` | `Textures/Cards/{0,1,2,3}/*.png` | 69 + 36 + 36 + 36 = 177 PNG | `content/art/manifest.json` |
| `content/art/cards/marks/` | `Textures/Cards/{ui_card_any,ui_joker_mask,ui_sign_discard,ui_sign_hand_card,ui_winning_mark}.png` | 5 PNG | `content/art/manifest.json` |
| `content/art/ui/` | `Textures/UI/*.png` 与 `{ui_bg_mainmenu,ui_lobby_bg,ui_game_room_bg}.jpg`、`Textures/icon.png` | 67 PNG + 3 JPG | `content/art/manifest.json` |
| `content/art/avatars/` | `Textures/UI/avatar/avatar01..18.png` | 18 PNG | `content/art/manifest.json` |
| `content/art/skills/` | `Textures/UI/Skill/*.png` | 10 PNG | `content/art/manifest.json` |
| `content/fonts/` | `Fonts/{ACGN-SetoPopGB-Flash.ttf,DFYuanW7-GB2312.ttf,Lets-go-Digital.TTF,num.ttf}` | 4 TTF | `content/fonts/manifest.json` |
| `content/audio/bgm/` | `Resources/Sounds/{openning,main_menu,room}.mp3` | 3 MP3 | `content/audio/manifest.json` |
| `content/audio/sfx/` | `Resources/Sounds/{button,card_down,dice,discard,game_deal,select_mahjong}.mp3` | 6 MP3 | `content/audio/manifest.json` |
| `content/audio/voice/{female,male}/mahjong/` | `Resources/Sounds/Mandarin/{Female,Male}/Mahjong/1..34.mp3` | 34 × 2 = 68 MP3 | `content/audio/manifest.json` |
| `content/audio/voice/{female,male}/skills/` | `Resources/Sounds/Mandarin/{Female,Male}/Skills/{Kong,Pong,SelfDrawn}.mp3` | 3 × 2 = 6 MP3 | `content/audio/manifest.json` |

- 每份清单为 JSON 数组，每条含 `source`（旧项目相对路径）、`target`（相对 `content/` 路径）、`usage`（用途）、`ninePatch`（可选四元组 `[left, top, right, bottom]`）。
- 新建 `tools/sync-content.ps1`：支持 `-RepoRoot`，把 `content/{rules.json,tiles.json,joker.json,variants.json,manifest.json,tables/,art/,fonts/,audio/}` 镜像同步到 `src/Mahjong.Client/content/`（删目标多余旧文件、保持幂等）；不修改 `content/tables/*.bytes` 与 `content/manifest.json`。

## 2 统一 Theme（`MahjongTheme.tres`）

落点 `src/Mahjong.Client/Theme/MahjongTheme.tres`，作为客户端所有 UI 场景的默认主题（或在 `project.godot` 的 `gui/theme/custom` 配置），取代各处零散样式覆盖。

- **字体**：默认字体 `res://content/fonts/DFYuanW7-GB2312.ttf`，默认字号 24（最小正文字号 ≥ 24，无豆腐块）；标题变体 `TitleLabel` 用 `ACGN-SetoPopGB-Flash.ttf`；数字变体 `TimerLabel` 用 `Lets-go-Digital.TTF`、`ScoreLabel` 用 `num.ttf`。
- **控件九宫格 `StyleBoxTexture`**：
  - `Button` 默认：`ui_button_blue.png`（变体 `YellowButton` 用 `ui_button_yellow.png`、`GreenBigButton` 用 `ui_btn_green_big.png`、`OrangeBigButton` 用 `ui_btn_orange_big.png`、`BlueLongButton` 用 `ui_btn_blue_long.png`、`YellowLongButton` 用 `ui_btn_yellow_long.png`）；`hover` 微亮、`pressed` 下移 2px、`disabled` 灰阶降透明。
  - `PanelContainer`：`ui_alert_bg.png`（弹窗变体 `SettingsPanel` 用 `ui_bg_settings.png`）。
  - `LineEdit`：`ui_input.png`。
  - `HSlider`：`ui_sider_bg.png` + `ui_sider_fill.png`。
  - `CheckButton` / `CheckBox`：`ui_toggle_background.png` + `ui_blue_toggle.png` / `ui_check_background.png` + `ui_check_mask.png`。
- `UiFont.Apply(Control)` 保留向后兼容，但优先读取 `MahjongTheme.tres` 的随包字体，不再回退系统默认字体。

## 3 四朝向牌面路径映射（纯 C# 可单测 + Godot 缓存）

```csharp
namespace Mahjong.Core.Content; // 或 Mahjong.Session/Mahjong.Client 共用路径器

public enum TileSpritePose : byte { Standing = 0, Flat = 1, BackStanding = 2, BackFlat = 3 }

public static class TileArtPaths
{
    public static int ToLegacyCode(TileType type);              // 11..19 万, 21..29 条, 31..39 筒, 41..44 风, 51..53 箭
    public static string RelativePath(byte relativeSeat, TileSpritePose pose, TileType type);
    public static string MarkPath(string markName);             // joker / winning / discard / any / hand
    public static string AvatarPath(ushort avatarId);           // 1..18 -> avatars/avatar01..18.png，越界钳制回 1
}
```

- 映射规则：
  - `relativeSeat == 0`（己方下）：`Standing` → `art/cards/0/0_<code>.png`、`Flat` → `art/cards/0/1_<code>.png`、`BackStanding`/`BackFlat` → `art/cards/0/1_00.png`。
  - `relativeSeat ∈ {1, 2, 3}`（右/上/左）：`BackStanding` → `art/cards/{s}/0_00.png`、`BackFlat` → `art/cards/{s}/1_00.png`、`Flat`/`Standing` → `art/cards/{s}/1_<code>.png`。
- Godot 侧 `src/Mahjong.Client/View/TileTextureCatalog.cs` 持有 `Dictionary<string, Texture2D>` 懒加载缓存，按 `res://content/` 前缀加载贴图；无反射、AOT 安全。

## 4 测试矩阵

新文件 `src/Mahjong.Tests/Content/ClientAssetManifestTests.cs`（不引用 Godot，直接校验磁盘文件与纯 C# 映射）：

| 用例 | 断言点 |
|---|---|
| `AllManifestEntries_ExistOnDiskAndCountsMatch` | 三份 `manifest.json`（art/fonts/audio）所有 `target` 文件均存在且计数对齐（278 PNG + 2 JPG / 4 TTF / 83 MP3） |
| `TileArtPaths_CoversAll34TilesAcross4RelativeSeats` | 34 种 `TileType` × 4 相对座位 × `Standing`/`Flat`/`BackStanding`/`BackFlat` 全部命中实际存在的 PNG |
| `AvatarPaths_Covers1To18AndClampsOutOfRange` | `1..18` 命中 `avatar01..18.png`，`0`/`19` 安全回退到 `avatar01.png` |
| `ServerContentManifestHash_RemainsUnchanged` | `ContentCatalog.Load` 校验服务端 `content/manifest.json` 与 `ContentHash` 不受客户端素材影响 |

## 5 判据 C1–C6

| 编号 | 判据 |
|---|---|
| C1 | `content/{art,fonts,audio}` 文件数精确对齐 §1 表；三份 `manifest.json` 无缺项；旧项目 `E:\learn\com.loveme.mahjong` 零改动 |
| C2 | `content/manifest.json` 与 `ContentCatalog.ContentHash` 字节级不变 |
| C3 | `tools/sync-content.ps1` 执行退出码 0，幂等同步到 `src/Mahjong.Client/content/` |
| C4 | `TileArtPaths` 单测覆盖 34 牌 × 4 视角 × 4 姿态与 18 头像，全绿 |
| C5 | `src/Mahjong.Client/Theme/MahjongTheme.tres` 在 Godot MCP 打开无加载错误，默认字体指向 `DFYuanW7-GB2312.ttf` |
| C6 | `dotnet build Mahjong.sln -warnaserror`、全量 `dotnet test`、`doc-gate -Fail` 全绿 |

## 实施记录

- 素材：`tools/import-client-assets.ps1` 一次性只读复制并生成三份清单（art 280 = 278 PNG + 2 JPG、fonts 4、audio 83）；§1 表逐行相加 PNG 为 277，原文「284」为算术笔误，已改；`ui_game_room_bg.jpg` 实为 PNG 内容，Godot 拒绝扩展名不符，入库目标改为 `.png`，清单 `source` 仍记原名，故 PNG 278、JPG 2。`ninePatch` 取自旧 `.meta` 的 `spriteBorder`，仅作记录；Theme 的边距按贴图尺寸单独设定。
- 同步：`tools/sync-content.ps1` 以 robocopy 镜像 `tables/ art/ fonts/ audio/` 与顶层 `*.json`，连跑两次退出码 0，`content/manifest.json` 未变。仓内顶层 JSON 实为 `rules/skills/suits/tiles`，同步按目录实际文件而非 §1 列的名字。
- 映射：`Mahjong.Core.Content.TileArtPaths` / `TileSpritePose`；`Mahjong.Client/View/TileTextureCatalog` 懒加载缓存；`UiFont.Apply` 改读 `MahjongTheme.tres`，不再用系统字体。
- Theme：`src/Mahjong.Client/Theme/MahjongTheme.tres`，`project.godot` 的 `[gui] theme/custom` 指向它；`CheckButton` 开/关图标按规格取 `ui_blue_toggle`/`ui_toggle_background`，成品开关组合留给 T-2。
- 验证：`ClientAssetManifestTests` 20 例通过；`dotnet build Mahjong.sln -warnaserror` 0 警告 0 错误。全量 `dotnet test` 1643 例通过；`doc-gate -Fail` 0 errors。C5：Godot MCP `resource_manage load` 打开 `MahjongTheme.tres` 无错误，`default_font` 为 `DFYuanW7-GB2312.ttf`，字号 24。
