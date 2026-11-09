# Agent Note: M1 T-3 页预算上调到 22528B

Status: implemented — `docs/milestones/M1/T-3-回放播放器.md` 的 budget 由 17408B 上调到 22528B，同批改 `tools/doc-gate/doc-budgets.json` 与 `doc-budgets-baseline.txt`，并把本批两篇 Note 与另一篇 Note 各登记为 8192B。

## Problem

T-3 页写实施记录前实测 16639B（17408B 的 95.6%，余 769B）。本批要在同页写 `## 实施记录`：真跑验证表（build/test/doc-gate/四个自检脚本/行为探针/交互九步）、实测数据（帧数、展开帧、startTick、SEEK 样本）、与规格的 4 条差异（含 `CR-M1SPEC-8`/`CR-M1SPEC-9`）、未覆盖 5 项、承接项；实测 +3814B，落笔后 20453B。下沉无落点：实施记录按体例只属本任务页，差异与承接是任务页「做了什么/跑出什么」的唯一登记处。

## Decision

1. `limitBytes` 由 17408 改为 22528（+5120）；落笔后实测 20453B，余 2075B，与 T-2 提额后余量（1100B）同量级而上限一致（T-2 亦为 22528）。
2. 同批改 `doc-budgets.json` 与 `doc-budgets-baseline.txt` 为同值 22528；本批三篇 Note（回放播放器架构、本页预算、ILCompiler 版本固定）各登记 8192B。
3. `docs/AGENTS.md` 不改：其预算行已写「经 Note 提额的按 `tools/doc-gate/doc-budgets.json` 精确登记」。

## Alternatives considered

- **维持 17408B、压缩实施记录**：只能留命令与计数，丢掉 4 条差异（含两个 CR）、未覆盖 5 项与承接落点；属删必填内容换绿灯。
- **提到 20480B**：落笔 20453B 仅余 27B，任何一次事实补充即红，不是现实档。
- **把实施记录拆独立页**：任务页答不出「做了什么、跑出什么」，且新增一页预算，与 T-1/T-2 体例不一致。
- **只改 json 不动 baseline**：G8 要求 json 值不大于 baseline，上调必须同提交改基线。

## Consequences

- G7/G8：json、baseline、本 Note 三处一致；`doc-gate -Fail` 复核本篇 ≤22528B 且 0 errors。
- 本页余量 2075B；后续再加事实先按「下沉 → 精简」，接近上限时另写 Note 再提额。
- 三篇 Note 的 8192B 与 baseline 同批登记，避免「登记了但文件不存在」的警告。
