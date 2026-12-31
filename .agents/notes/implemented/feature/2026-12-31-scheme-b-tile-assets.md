# Agent Note: 方案 B 麻将牌底 / 牌面分离与 3× 浮雕重制

Status: implemented — 旧版 177 张预烘培低分牌图替换为 8 张 3× 景泰蓝空白牌底 + 34 张 4× 超采样阴刻浮雕透明牌面，运行时按 `(skin, seat, pose, type)` 懒合成无 mipmap 的 `ImageTexture`。

## Problem

旧版四方位麻将牌贴图（`content/art/cards/{0,1,2,3}/*.png`，共 177 张）分辨率仅 `76×118`，在手机和平板高分屏上明显发糊；视觉上高饱和亮绿背、灰白底面也与新中式翡翠玉石风的 `ui_v2` 界面割裂。同时若用 AI 逐张直出 177 张牌，容易出现牌体尺寸漂移、汉字错漏与四方位透视不一。

## Decision

1. **牌底 / 牌面分离（共 42 张替代 177 张）**：
   - `content/art/cards/bases/cobalt/` 存放 8 张 3× 原生青花琉璃蓝空白 2.5D 牌底：`standing_0`、`flat_v`、`back_flat_v`（`228×354`），`flat_h`、`back_flat_h`（`372×324`，匹配 `Table.cs` 横置侧家倒牌宽高比），`back_standing_top`（`237×360`），`back_standing_right` / `back_standing_left`（`150×360`）。
   - `content/art/cards/bases/inkgreen/` 存放 8 张同尺寸**深碧玉绿（A 档）**空白牌底（默认皮肤；仅替换蓝釉区域，精修 `flat_h` 底部接缝平滑度并同步修净 `cobalt/flat_h.png`）；`ClientSettingsData.TileSkin` 持久化至 `user://settings.json`，支持在设置页「牌背样式」实时切换 `墨玉绿` / `青花蓝`。
   - `content/art/cards/faces/` 存放 34 张 `256×320` 4× 超采样透明牌面（`11.png`–`53.png`）：万/风/中/發为书法楷体，筒子与白板内部留白透明镂空，一条为传统三色扁平阴刻孔雀纹样；统一施加左上槽内暗影、槽外浅凹折痕与右下槽外暖白瓷沿高光的阴刻浮雕效果，因此保留牌底原始亮度亦不刺眼。
2. **纯字符串路径映射（`Mahjong.Core/Content/TileArtPaths.cs`）**：
   - 提供 `DefaultSkin`、`IsBackPose`、`BasePath(relativeSeat, pose, skin)`、`FacePath(type)` 与 `FaceRotationQuarterTurns(relativeSeat, pose)`，预留多皮肤扩展目录。
   - 左右家倒牌采用横置 2.5D 底图（翡翠底座朝向屏幕下方），仅在合成阶段旋转透明牌面（右家逆时针 90°、左家顺时针 90°）。
3. **运行时懒合成与采样（`Mahjong.Client/View/TileTextureCatalog.cs`）**：
   - 保持 `GetTile(relativeSeat, pose, type)` 签名不变，复用 `Table`、`RoundResultDialog` 与 `HorseRevealPanel`（包括翻马 shader）。
   - 源图读出后若处于压缩态先 `Decompress()` 并统一为 `Rgba8`，合成后直接创建 `ImageTexture` 并按 `(skin, seat, pose, code)` 缓存；不生成 mipmap（与头像 `256×256` 导入设置一致），避免 Godot `GL Compatibility` 缩小窗口时触发盒式滤波低级 mipmap 导致牌面发糊。
4. **保持服务端兼容**：`content/manifest.json` 的 `contentHash` 维持不变，仅更新 `content/art/manifest.json` 并通过 `tools/sync-content.ps1` 镜像至客户端。

## Alternatives considered

- **方案 A（预烘培 177 张 3× 整图直接替换）**：不改渲染代码但包体大、后续换牌背皮肤需要重烘焙全部 177 张图，放弃。
- **在设置页加入三档亮度调节**：加上阴刻浮雕后原始亮度通透且不刺眼，用户确认无需额外亮度档位，避免增加无谓设置项，放弃。
- **运行期每张牌挂两层 `TextureRect` 节点**：会导致 `HorseRevealPanel` 的翻马溶解 shader 及现有节点动画目标复杂化，放弃；改为 `TileTextureCatalog` CPU 一次合成并缓存 `ImageTexture`。

## Consequences

- 牌面素材文件数从 177 降至 50（34 张共用浮雕牌面 + 2 套 × 8 张牌底），新增皮肤只需添加 `content/art/cards/bases/<skin>/` 下 8 张牌底并接入 `TileArtPaths.IsKnownSkin`。
- `ClientAssetManifestTests` 覆盖 8 种 `(seat, pose)` 牌底、34 张牌面及 `PinnedServerContentHash` 校验。
- 首次请求某 `(seat, pose, type)` 组合时有一次轻量 CPU `BlendRect` 开销，之后完全命中 `_tileCache`；单局内组合有限且按需懒加载。
