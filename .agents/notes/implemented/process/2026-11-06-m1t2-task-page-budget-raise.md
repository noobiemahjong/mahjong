# Agent Note: M1 T-2 页预算上调到 22528B

Status: implemented — `docs/milestones/M1/T-2-回放文件.md` 的 budget 由 17408B 上调到 22528B，同批改 `tools/doc-gate/doc-budgets.json` 与 `doc-budgets-baseline.txt`，并把本批两篇 Note 登记为 8192B。

## Problem

T-2 页写实施记录前实测 16600B（17408B 的 95.4%，余 808B）。本批要在同页写 `## 实施记录`（日期与强度、文件级改动、真跑验证表、与规格的差异、未覆盖与边界、遗留与承接）并把 §8 十行「实现时填」回填为八文件 84 例的用例数；实测记录与回填合计 +4828B，落笔后 21428B。下沉无落点：实施记录按体例只属本任务页，§8 用例数是判据 B8 与 C9 的唯一登记处，拆到别页会让任务页答不出「做了什么、跑出什么」。

## Decision

1. `limitBytes` 由 17408 改为 22528（+5120）；落笔后实测 21428B，余 1100B，与 T-1 提额后余量（1288B）同一量级。
2. 同批改 `doc-budgets.json` 与 `doc-budgets-baseline.txt` 为同值 22528；两篇本批 Note（回放文件格式决策、process 本预算）各登记 8192B，不新增第三篇。
3. `docs/AGENTS.md` 不改：其预算行已写「经 Note 提额的按 `tools/doc-gate/doc-budgets.json` 精确登记」，且该文件 6135B / 6144B 只剩 9B，加一句即触发 G7。

## Alternatives considered

- **维持 17408B、删 §9 判据或 §8 表**：判据与登记行只增不减，删条目换绿灯属质量事故。
- **提到 20480B**：实测 21428B 已超 948B，落笔即红，不是现实档。
- **提到 24576B**：余 3.1KB，与「接近上限再提额」的先例口径不符。
- **把实施记录压到 808B**：只剩命令与计数，丢掉 CR、S13/S14/S15 差异与承接项，M0.3、T-1 样本记录均为 3.7–4.1KB 体例。
- **把实施记录拆成 `M1/T-2-实施记录.md`**：任务页与记录分离、§8 回填仍留原页，跨页对照成本高且新增一页预算。
- **只改 json 不动 baseline**：G8 要求 json 值不大于 baseline，上调必须同提交改基线。

## Consequences

- G7/G8：json、baseline、本 Note 三处 22528 同值；`doc-gate` 复核本篇 ≤22528B 且 0 errors。
- 本页余量 1100B；后续再加事实先按「下沉 → 精简」，接近上限时另写 Note 再提额，不改 `docs/AGENTS.md` 表行。
- 两篇 Note 的 8192B 与 baseline 同批登记，避免「登记了但文件不存在」的警告。
