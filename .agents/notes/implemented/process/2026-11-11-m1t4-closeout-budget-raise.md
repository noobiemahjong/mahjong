# Agent Note: M1 T-4 收口页与新文档预算登记

Status: implemented — 收口页要容纳实施记录与证据表、新文档按档登记，故在同一提交里提额并登记。

## Problem

T-4 页在规格阶段已用掉 18373/18432 字节，只剩 59 字节余量；收口要写实施记录（真跑命令、退出码、性能六项实测、差异与承接项），远超余量。同批新建两篇文档（`docs/subsystems/replay.md`、`docs/cookbook/replay.md`）在 `doc-budgets` 里没有条目，门禁只报警告不拦，但「未登记就提交」会让 G7 的精确登记失效。

## Decision

- 按 `docs/AGENTS.md` 的「下沉 → 精简 → 提额」顺序处理：T-4 页先精简重复表述，仍不足则提额，并在同提交内改 `tools/doc-gate/doc-budgets.json` 与 `doc-budgets-baseline.txt`。
- 新文档按 tier 档位登记：`docs/subsystems/replay.md` 10240、`docs/cookbook/replay.md` 8192；实测值分别为 7299 与 4094。
- 实际登记值：T-4 页 18,432 → 30,720（收口后实测 29,060B）；`tools/aot-smoke/README.md` 4,096 → 6,144（回补 U-3 为守 4KB 删掉的既有判据：stderr「case-sensitive whole text」、`-TimeoutSeconds` 默认 60、`-GodotExe` 覆盖示例、preflight「no AOT pass is claimed」；回补后实测 4,989B）；`docs/subsystems/client.md` 10,240 → 11,264（回补 U-4 返工为守 10KB 删掉的一处结算层事实「继续/重开/返回可见」，实测 10,264B）；新增三篇 Note 各 8,192。
- 已登记的四篇同批文档（client/session/architecture/replay-format）实测均在原预算内，不改预算值，改动量由同提交的正文体现。

## Alternatives considered

- **把实施记录拆到单独文档/Note**：违反「里程碑收口时在同一篇补结果」与「结果落 master」，会把三处证据拆散。
- **删判据或证据锚点压回原预算**：根 `AGENTS.md` 红线禁止「删必填内容换绿灯」。
- **新文档先不登记、只留 G7 警告**：门禁不红但登记缺口进入下一批，审计时无法区分「未登记」与「超预算」。

## Consequences

- 预算条目与 `doc-budgets-baseline.txt` 必须同提交变更（G8：json ≤ baseline）。
- 后续再改 T-4 页正文需先看新预算余量；`subsystems/replay.md` 与 `cookbook/replay.md` 的预算按子系统/cookbook 档继续适用。
