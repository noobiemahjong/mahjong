# Agent Note: 狂放国风飞白书法技能大字与四技能独立动作签名

Status: implemented — `ui_Pong` / `ui_Kong` / `ui_Self_Drawn` / `ui_Rob_Kong` 已升级为狂放飞白毛笔书法大字，`TableAnimationQueue` 为四种技能实现完全独立的动作签名并全部锚定在触发者/赢家座位。

## Problem

上一版虽然修复了淡出提前并行的问题，但圆润字体偏素，碰与杠除颜色外动作雷同，且自摸居中无法一眼辨认是谁赢牌。

## Decision

- **狂放飞白书法大字（Nano Banana 2×2 精灵表，`tools/slice-ai-skill-fx.py --wordmarks-only`）**：
  - 使用四象限裁切 + alpha 包围盒紧裁，完整保留 `碰` 的飞溅墨点与 `杠` / `抢杠` 的雷电尖角。
  - 统一 `240px` 高按原比例导出并同步至 `content/art/skills/` 与 `src/Mahjong.Client/content/art/skills/`。
- **7 张程序化白色叠加光效底图**：新增 `fx_lightning.png`（分叉闪电）与 `fx_pillar.png`（冲天能量柱），连同 `fx_ring`/`fx_glow`/`fx_spark`/`fx_sunburst`/`fx_slash` 全部走 Additive 着色复用。
- **四套独立动作签名（全部锚定在略微内收的四座坐标 `0:(0.50,0.68)`、`1:(0.74,0.48)`、`2:(0.50,0.26)`、`3:(0.26,0.48)`）**：
  - `Pong`（`1.35s`）：左右双弧从 `±260px` 夹击对撞 + 翠玉冲击波 + 碎星 + `碰` 从 `0.4x` 弹开驻留。
  - `Kong`（`1.55s`）：垂直金色闪电 + `杠` 高空重砸挤压回弹 + 冲天金柱 + `3px` 微震屏 + 三环金波与金粉。
  - `Win`（`2.15s`，赢家座位原地爆发）：冲天金柱 + 旋转金阳 + 三环金红冲击波 + 双残影 + 40 颗烟花星芒 + 28 颗缓落星雨。
  - `RobKong`（`2.20s`，赢家座位原地爆发）：斜向猩红闪电截杀 + 双道猩红/金斩痕 + 倾斜重砸回正 + `5px` 震屏 + 44 颗猩红金火星。
- **底部操作按钮层级、适度简化异形书法徽章与脉冲**：`ui_button_skill_{pong,kong,win,pass}.png` 采用与狂草大字同源、去除了过密碎纹的 `160×160` 浮空书法异形徽章（翠玉流弧「碰」、单框鎏金八角「杠」、八瓣朱红金莲「胡」、素雅浅玉海棠印「过」）；`Table.tscn` 拉开大小层级（`Win` `96×96`、`Kong/Pong` `84×84`、`Pass` `62×62`），`Table.cs` 为可见态 `Win` 按钮添加 `0.9s` 呼吸缩放与提亮脉冲。

## Alternatives considered

- **继续把自摸放在屏幕正中**：缺乏归属感，放弃。
- **碰与杠共用砸入模板只换色**：缺乏辨识度，放弃。

## Consequences

- `content/art/manifest.json` 清理 45 个未使用旧版美术资源（43 PNG + 2 JPG，含 `ui_*_fade.png`）并新增 `fx_lightning.png`、`fx_pillar.png`，共 276 条（276 PNG / 0 JPG）；`ClientAssetManifestTests` 对应更新为 276 PNG / 0 JPG / 276 总数。
- 震屏作用于当次 `fxRoot`，随 `KillAllTweens()` 一并清理归零，不污染 `BoardRoot`。
