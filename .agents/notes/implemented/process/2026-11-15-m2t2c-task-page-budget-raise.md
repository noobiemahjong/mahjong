# Agent Note: M2 T-2c 批三篇文档提额（任务页 / client.md / 变异台账）

Status: implemented — 本批 `tools/doc-gate/doc-budgets.json` 三处上限上调，与 `doc-budgets-baseline.txt` 同批同值：T-2c 页 32768→40960、`docs/subsystems/client.md` 11264→14336、`docs/reference/mutation-ledger.md` 77824→86016。

## Problem

T-2c「客户端镜像与输入接线」要把实施记录、CR 台账与验收证据落在同一叶，并同批改三篇既有文档：任务页、`client.md`、变异台账。三篇在改动前都已贴近或撞上原上限，而 [docs/AGENTS.md](../../../../docs/AGENTS.md) 规定判据、CR、编号只增不减，能动的只有重复表述。

1. **T-2c 页**写实施记录前 32108 B / 32768 B，只剩 660 B；还要追加 D1–D6 交付、真跑命令与退出码、证据相对路径、CR-08…21 共 14 条差异、未跑与承接（C7 未过、C8 PARTIAL、F5 运行态未复验、变异未跑、AOT/两机归 T-5）、CONTRACT §9 空白表回填，以及 §11 的 21 行 CR 表。
2. **`client.md`**新增 §7 局域网对局（`LanMatch` 移交、`LanConnection` 线程模型与队列容量、`EventViewCore`、`LiveView` 的 seq/Ack、`LanGame` 六步、`MeldKind` 扣减表）与 §8 命令上行（21 B 线上字段、`requestId`/`clientSeq`、唯一出口），精简后仍超 11264 B。
3. **变异台账**新登 ML-237…ML-254 共 18 条，每条五列：位置 / 变异 / 覆盖用例或缺口 / 依据链接（指向 T-2c 页）/ 未跑；条目只增不减，原 77824 B 装不下。

## Decision

三处上限同批上调，registry 与 baseline 同值生效；实测字节为改后 `stat -c%s` 读数：

| 篇 | 原上限 | 新上限 | 当前实测 | 为何不能下沉/精简 |
|---|---|---|---|---|
| `docs/milestones/M2/T-2c-客户端镜像与输入接线.md` | 32768 | 40960 | 40722 | 实施记录与 CR 表是任务验收的唯一落点；判据 C1–C12、CR-01…21 一条未删 |
| `docs/subsystems/client.md` | 11264 | 14336 | 13397 | 局域网控制器、命令上行与 `MeldKind` 扣减表在子系统的唯一归宿；`architecture` 只留一段定位与链接 |
| `docs/reference/mutation-ledger.md` | 77824 | 86016 | 81436 | 台账是变异条目的唯一登记处，五列皆必填，编号连续不复用不重排 |

1. **T-2c 页 32768 → 40960（实测 40722 B）**。提额前按顺序走完前两步：下沉——§1 入口段与 §4 D5/§9 的重复步骤收敛到一处，§2 大厅行里随 `LanConnection` 抽取而失效的行号细节删除，段名/错误文案归属只留 §3 行内；精简——§4 D2 的 Ack 条与 §4 D3 的 seq 条在 CR-20 之后口径重复，改为一处写规则、另一处引用，§7 C4 与 CR-20 同源。判据 12 条、CR 21 行、ML 编号一条未删。
2. **`client.md` 11264 → 14336（实测 13397 B）**。同样先精简：合并「视图每批重建/不重放」与 §3 的重复表述，改写 §6「网络不在本页」的过期口径；仍超原额，因为新增的 §7/§8 是局域网控制器与命令上行的第一个也是唯一落点。
3. **变异台账 77824 → 86016（实测 81436 B）**。18 条待跑条目每个字段都是必填（照做所需的变异与判死闸，加上回填用的结果列），压字段等于删判据；台账不拆文件。

## Alternatives considered

- **T-2c 实施记录下沉到 `docs/reference/` 或 M2 结果段**：M2 结果要到 T-5 收口才写，中间没有落点；reference 放可复现证据、不放任务验收，下沉会让判据与证据分家。
- **CR-08…21 只留在 `.agent-work/m2t2c/CONTRACT.md`**：该目录 gitignore 不入库，入库的 CR 台账必须在本页 §11，否则读者看不到差异登记。
- **两形态长度表与用例计数移进 `docs/specs/protocol.md`**：protocol 是线上格式契约，座位与观战的解码策略归 Session 读取器与 §4 D1，移过去会制造第二份长度表。
- **局域网控制器写进 `docs/architecture.md`**：architecture 只放实现地图与 seam，类型级细节归 `subsystems/`；写进去既撑爆该页也违反 tier。
- **按通用档判红（task 14 KB / subsystems 10 KB / reference 64 KB）**：三篇都已是该档上界的实际产物（判据 12 条、CR 21 条、ML 18 条），通用档装不下任何一条证据，提额是唯一可行解。
- **把台账按任务拆成多个文件**：能绕开单文件上限，但「唯一登记处」被拆散，编号连续性与结果回填要跨文件维护。
- **只提额度不改 baseline**：G8 以 baseline 为准，不同值会同时报「registry 超基线」与「file is over budget」两条，提额不生效。

## Consequences

- G7/G8：`doc-budgets.json` 与 `doc-budgets-baseline.txt` 同批同路径同值，三篇不再有「file is over the registered budget」的 ERROR；额度只看 registry 精确登记，不按通用档判红。
- 三篇余量都只有数百字节：下次改本页、`client.md` 或台账前必须先压缩等量内容，再扩写须另开提额并同批更新本篇的三行实测值。
- 提额理由的权威在本篇；`.agent-work/m2t2c/u7a-notes.md`（gitignore，不入库）只是写作期草稿，不再承担登记职责。
- 后续任务页沿用同一流程「实测 → 下沉 → 精简 → 提额」，每次上调都在同提交改 baseline 并写 Note。
