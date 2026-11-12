# Agent Note: M2 T-2 任务页与 architecture/session 页提额

Status: implemented — T-2 页 22528→32768、architecture 10240→12288、session 10240→12288、变异台账 69632→77824；两篇 Note 按 8192 登记，registry 与 baseline 同批生效。

## Problem

T-2 的验收证据必须留在任务页上：四段实施记录（文件级改动、真跑表、与规格差异、遗留承接）里，差异要逐条对 CR-M2T2-01…28，承接要写清 T-3/T-4/T-5 的落点。写之前三个页都在上限：

- [T-2 页](../../../../docs/milestones/M2/T-2-传输与会话宿主.md) 22523 B / 22528，只剩 5 B；
- [architecture.md](../../../../docs/architecture.md) 9754 B / 10240，加 `Network`/`Protocol` 两个组成词与核心循环、Seam 各 1–3 行就顶满；
- [session.md](../../../../docs/subsystems/session.md) 10203 B / 10240，只剩 37 B，而事件种类 13→15、payload 记录 14→16、`GameSession` 公开面七个座位成员与可见性两层口径都要在同一页改。

先走前两步：下沉——字节表、Welcome 六键、队列常量都只留一处（代码或 specs），任务页只写文件级改动与锚点；精简——真跑表只留命令/退出码/计数，差异压成单句并把理由让给传输与宿主 Note 与 CR 表。做完 T-2 页仍需约 8.3 KB：差异 12 条、承接 5 条、真跑 7 行无法再删，删任一条就等于少一条验收证据；architecture 与 session 两页同样只能加事实行。

## Decision

1. 四个已登记页提额，精确路径登记（G7/G8 要求 registry 每条都在 baseline 且不高）：

| 页 | 原登记 | 新登记 | 实测字节 |
|---|---|---|---|
| [T-2 传输与房主内嵌会话](../../../../docs/milestones/M2/T-2-传输与会话宿主.md) | 22528 | 32768 | 30831 |
| [architecture](../../../../docs/architecture.md) | 10240 | 12288 | 10902 |
| [session](../../../../docs/subsystems/session.md) | 10240 | 12288 | 11155 |
| [mutation-ledger](../../../../docs/reference/mutation-ledger.md) | 69632 | 77824 | 74689 |
| [传输与宿主 Note](../../../../.agents/notes/implemented/architecture/2026-11-12-session-network-host.md) | — | 8192 | 5916 |
| 本篇 | — | 8192 | —（按 8192 登记） |

2. T-2 页 32768 而不是 30720：实测 30831 已越过 30 KB，取证行再删会伤判据；余量约 1.9 KB 留给审核返工（R-I1）与真跑表补行。
3. 台账 69632→77824：ML-206…ML-234（29 条）按真实覆盖点登记，单条约 260 B；旧余量 3548 B 装不下，余量留给 T-3/T-4/T-5 续号。
4. `docs/AGENTS.md` 的预算表不动；精确额度只在本批六条 `doc-budgets.json` 条目生效，`doc-budgets-baseline.txt` 同批同值。

## Alternatives considered

- **把实施记录下沉到 reference 或 M2 结果**：M2 结果要到 T-5 才写，中间没有落点；reference 放证据不放任务验收，下沉后判据与证据分家。
- **T-2 页压到 28672（契约的建议值）**：实测终稿 30831，压到 28672 只能删差异条或真跑行 —— 差异条正是 28 条 CR 的闭环证据，删了等于不闭环。
- **session.md 只加事件数、不补座位成员**：`GameSession` 公开面缺七个成员后，T-3/T-4 的读者会去代码里找契约，违背「子系统的类型/语义/契约」定位。
- **architecture 保持 10240 只改组成表**：`Network`/`Protocol` 各加一行已超 1 KB 余量的两倍；核心循环与 Seam 是「当前实现地图」的必填段，砍一留一没有判据。
- **只改 json 不改 baseline**：G8 直接报「registry path is missing from baseline」的 ERROR。
- **台账按通用 reference 上限 64 KB 卡死**：本批 29 条真实覆盖点写不进去，只能不登记 —— 变异台账「只增不减」的纪律会被破坏。

## Consequences

- `doc-budgets.json` 与 `doc-budgets-baseline.txt` 同批改四条、各加两条；无旧值残留，G8 通过。
- T-2 页余量 1.9 KB 只吸收措辞修正与审核返工的补行；再增内容须同批等量压缩或另开提额。
- architecture/session 两页余量各约 1.1–1.4 KB，只够后续批次的事实行；再改先「下沉 → 精简」。
- 后续任务页照同一流程「实测 → 下沉 → 精简 → 提额」并同批写 Note，不按通用「单篇 task 14 KB」判红。
