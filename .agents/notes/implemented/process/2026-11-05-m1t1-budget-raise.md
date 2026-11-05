# Agent Note: M1 T-1 页预算上调到 20480B

Status: implemented — `docs/milestones/M1/T-1-SessionStream正式化.md` 的 budget 由 16384B 上调到 20480B，同批改 `tools/doc-gate/doc-budgets.json` 与 `doc-budgets-baseline.txt`，并把本批两篇 Note 登记为 8192B。

## Problem

T-1 页在 M1 规格批收尾时实测 15313B（16384B 的 93.5%，余 1071B）。本批须在同页写 `## 实施记录`（日期与强度、文件级改动、真跑验证表、与计划的差异、遗留与承接）并把 §8 测试矩阵 6 格「实现时填」回填真实用例数；对照 `docs/milestones/M0.3/T-2-庄家计分.md` 与 `T-3-抢杠与承包.md` 的实施记录 3880B / 4118B，本页记录加回填约 3900B，合计约 19213B，必超 16384B。下沉无落点：实施记录按体例只属本任务页，§8 用例数是判据 B8 的唯一登记处；拆到别页会让任务页答不出「做了什么、跑出什么」。

## Decision

1. `limitBytes` 由 16384 改为 20480（+4096，唯一现实档）；落笔后实测 19192B，余约 1288B。
2. 同批改 `doc-budgets.json` 与 `doc-budgets-baseline.txt` 为同值；两篇本批 Note（architecture 决策、process 本预算）各登记 8192B，不新增第三篇。
3. `docs/AGENTS.md` 不改：其预算行已写「经 Note 提额的按 `tools/doc-gate/doc-budgets.json` 精确登记」，且该文件 6135B / 6144B 只剩 9B，加一句即触发 G7。

## Alternatives considered

- **维持 16384B、删 §9 判据或 §8 表**：判据与登记行只增不减，删条目换绿灯属质量事故。
- **把实施记录拆成 `M1/T-1-实施记录.md`**：任务页与记录分离、§8 回填仍留原页，跨页对照成本高且新增一页预算。
- **把实施记录压到 1071B**：只剩命令与计数，丢掉偏差与承接项，M0.3 样本两篇均为 3.9–4.1KB 体例。
- **提到 24576B**：高出实测约 5.5KB，与「接近上限再提额」的先例口径不符。
- **只改 json 不动 baseline**：G8 要求 json 值不大于 baseline，上调必须同提交改基线。

## Consequences

- G7/G8：json、baseline、本 Note 三处 20480 同值；`doc-gate` 复核本篇 ≤20480B 且 0 errors。
- 本页余量约 1.25KB；后续再加事实先按「下沉 → 精简」，接近上限时另写 Note 再提额，不改 `docs/AGENTS.md` 表行。
- 两篇 Note 的 8192B 与 baseline 同批登记，避免「登记了但文件不存在」的警告。
