# Agent Note: 统一 AI UI 控件底图与紧凑九宫格 StyleBoxTexture

Status: implemented — `content/art/ui_v2/` 由两张风格统一的 Nano Banana 无字精灵表经 `tools/slice-ai-ui-kit.py` 切图派生，`MahjongTheme.tres` 全量接入 `StyleBoxTexture`。

## Problem

`StyleBoxFlat` 纯色方案与 Nano Banana 概念图质感差距明显（缺少高光倒角、立体唇边、翡翠渐变、回纹金角与胡牌绶带）；此前的手绘位图九宫格则因按钮 `texture_margin` 上下合计 56px，在 44px 高的小按钮上被压扁变形。

## Decision

- **一次出全套精灵表**：以概念图为参考，用 Nano Banana 生成两张纯 `#FF00FF` 品红底、无文字、零外阴影、无重叠的精灵表（按钮与胡牌绶带 2×3；回纹标题栏、瓷白卡、薄荷内托、大赢家卡、听牌卡、输入框、滑条轨与填充共 9 件），避免逐件生成导致风格飘移。
- **脚本自动化抠图与状态派生（`tools/slice-ai-ui-kit.py`）**：
  - 用 `min(R, B) - G` 品红超量法抠图并做 2px 邻域去溢色，保护珊瑚红/金色边缘不被误抠。
  - 按钮统一 `256×72`，`MahjongTheme.tres` 的按钮九宫格取 `L=26, R=26, T=16, B=20`（上下合计 `36px < 44px`），避免小按钮压扁。
  - `hover` / `pressed` / `disabled` 由单张 `normal` 底图确定性派生（提亮/压暗下移 2px/去饱和），保证多状态像素级对齐；`header_draw_filigree` 由翡翠顶栏去绿留金派生；`input_focus` 由输入框边缘着色青蓝派生。
  - 对九宫格水平中段做中位数平滑以消除拉伸接缝；磨砂玻璃按钮保留斜向高光不做平滑。
- **细边框补丁与标题图**：针对列表（`SubCard`）、输入框（`LineEdit`）和返回/设置按钮（`FrostedButton`）初版双层厚边框过重的问题，单独用 Nano Banana 补出一张单层细描边补丁表（`--slim-patch`）并同步收紧九宫格边距：`FrostedButton` `L/R=16, T/B=12`、`SubCard` `14`、`LineEdit` `L/R=12, T/B=10`（聚焦态仅外圈 5px 细边着青蓝）；同时按概念图风格生成带倾斜麻将装饰牌的立体标题图 `title_logo.png`（`--title-logo`，替换 `Startup.tscn` 原文字标题与左右散牌）。

## Alternatives considered

- **继续使用 `StyleBoxFlat`**：跨分辨率稳定但视觉质感与概念图差距大，放弃。
- **逐控件单独调用 AI 生图**：不同批次的高光角度、圆角和色调容易不一致，放弃。
- **使用绿幕 `#00FF00` 抠图**：与本套翡翠绿/薄荷绿主题色冲突，放弃。

## Consequences

- `Startup`、弹框、大厅、设置页与结算页共享同一套 AI 底图与材质语言；按钮在 44px–84px 高度下均无九宫格压扁。
- `tools/gen-ui-v2-kit.ps1` 已由 `tools/slice-ai-ui-kit.py` 替代移除。
- `content/art/manifest.json` 新增 33 条 `art/ui_v2/*.png`（含 `title_logo.png`），`ClientAssetManifestTests` 对应计数更新为 311 PNG / 313 总数。
- 产出同时写入 `content/art/ui_v2/` 与 `src/Mahjong.Client/content/art/ui_v2/`，不触碰服务端 `content/manifest.json`。
