# Agent Note: 重写 README 并提升字节预算至 8 KB

Status: implemented — `README.md` 重写为面向玩家与开发者的现代中文展示页（含徽标、实机截图、玩法速览与架构图），`tools/doc-gate/doc-budgets.json` 与 `tools/doc-gate/doc-budgets-baseline.txt` 将 `README.md` 预算由 4096 字节调整至 8192 字节。

## Problem

原 `README.md` 为早期占位稿，缺少项目徽标、实机画面、玩法规则速览、架构概览与下载入口；在保持单页可读与完整导航的前提下，4 KB 预算无法容纳这些内容。

## Decision

将 `README.md` 扩写为居中头图、徽标、三张 1280×720 实机截图（`docs/assets/screenshots/`）、核心特性、玩法规则速览、Mermaid 架构概览、下载试玩、源码构建、文档导航与许可证十个板块，同步在 `tools/doc-gate/doc-budgets.json` 将 `README.md` 的 `limitBytes` 由 `4096` 上调至 `8192`（符合 `docs/AGENTS.md` G8 提额需登记与附 Note 的约束）。

截图直接由本机 Godot 4.7.2 客户端渲染帧保存（`main-menu.png`、`in-game.png`、`round-settlement.png`），存放在 `docs/assets/screenshots/`，确保画面与当前代码一致且可随界面迭代原地替换。

## Alternatives considered

1. 保持 4 KB 预算并把玩法速览与架构图外链出去：放弃，用户明确要求 `README.md` 呈现更丰富的展示信息，首页直接可读比多层跳转更符合开源仓库入口定位。
2. 新建中英双语两套 README（`README.md` + `README.en.md`）：放弃，本项目文档体系以中文为主，双语会增加维护同步成本。

## Consequences

访问仓库首页即可直观了解游戏画面、规则、架构与下载构建方式；`README.md` 的预算上限变为 8 KB，后续调整仍受 `doc-gate` G1/G2/G3/G7/G12 门禁约束。

`docs/assets/screenshots/` 中的 PNG 文件随仓库提交，后续若主界面、牌桌或结算弹窗布局有较大改动，可重新截取并替换同名文件。
