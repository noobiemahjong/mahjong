# T-7：旧流清理、Note 转正、文档对齐与 AOT 收口

状态：见任务表
依赖：[T-6](T-6-局域网客机镜像与UI统一.md)
对应 master：[M2.6](../M2.6-同构架构重构.md)
验收：L1（`dotnet build Mahjong.sln -warnaserror` + `dotnet test Mahjong.sln` 全绿）+ L2（`doc-gate -Fail` 0 error 0 warn）+ L3（`tools/aot-smoke/aot-smoke.ps1` + LAN 双进程 & 回放冒烟）；C1–C7 全过。

## 1. 目标

清除 T-3a..T-6 过渡期冻结保留的旧事件流代码与旧会话类，将同构引擎正式定名为唯一 `GameSession` 并沿用 `LocalSessionFactory` 替换其内部实现，完成全仓文档对齐，解锁 M2.5 后续表现任务与 M3，并通过全量 L1/L2/L3 收口门禁。

## 2. 代码清理与定名收口

1. **删除旧事件流实现**：移除旧 `GameSession`、`SessionEventKind`、`SessionEvent`、`SessionEventBuffer`、`SessionEventPayloads`、`SessionEventPayloadReader`、`SessionRequestRegistry`、`ISessionRequestSink` 及旧 `Stream/*` 编码/读取器，确认全仓零 `RequestOpened`、`RequestClosed`、`EventViewCore`、`LiveView` 残留。
2. **正式定名（不撞名）**：将 `IsomorphicGameSession` 定名为唯一 `GameSession`；将 `IsomorphicSessionFactory` 合并进既有 [LocalSessionFactory.cs](../../../src/Mahjong.Session/LocalSessionFactory.cs)（保留 `Create` / `CreateSinglePlayer` / `CreateFourBots` 并补充镜像创建工厂方法），更新全部引用。
3. **测试套件收口**：保留经 T-3a 适配的规则回归资产与 T-5 迁移后的宿主测试，清理仅针对旧 15 种事件字节表的废弃测试，确认全仓单测零失败、零 `[Fact(Skip=...)]`。

## 3. 文档与决策记录对齐

1. **Agent Note 转正与交叉引用**：
   - 将 `.agents/notes/proposed/architecture/2026-12-01-sgs-isomorphic-flow-refactor.md` 迁至 `.agents/notes/implemented/architecture/`，改 `Status: implemented — ...` 并按规则去除 spec-speak；
   - 在已过时的 [2026-10-28-local-view-vs-mirror.md](../../../.agents/notes/implemented/architecture/2026-10-28-local-view-vs-mirror.md)、[2026-11-05-session-stream-layer.md](../../../.agents/notes/implemented/architecture/2026-11-05-session-stream-layer.md) 与 [2026-11-15-m2t2c-client-mirror-and-input.md](../../../.agents/notes/implemented/architecture/2026-11-15-m2t2c-client-mirror-and-input.md) 补充「已被 D25 / M2.6 同构架构 Note 取代」的交叉链接（不修改原决定本身）。
2. **同步架构、子系统与协议文档**：
   - 终检 [docs/DESIGN.md](../../DESIGN.md)（D25 与各节已在开工前统一，此处仅核对无实现偏差）；
   - 更新 `docs/architecture.md`、`docs/subsystems/{core,flow,session,replay,network,client}.md` 与 `docs/specs/{protocol,replay-format}.md`；
   - 在 `docs/milestones/M2.6-同构架构重构.md` 回填 `## 结果`，在 `docs/milestones/README.md` 将 M2.6 标为 `已完成`，并将 M2.5 状态恢复为 `进行中`（继续施工 T-5..T-7）；
   - 同步 `tools/doc-gate/doc-budgets.json` 与 `doc-budgets-baseline.txt`。

## 4. 全量验收与 AOT 收口（L1 + L2 + L3）

- **L1**：`dotnet build Mahjong.sln -warnaserror` 与 `dotnet test Mahjong.sln` 全量 0 警告、0 失败（含跑一次 `Category=LongRunning` 的 200 种子七端对拍）；
- **L2**：`pwsh -File tools/doc-gate/doc-gate.ps1 -Fail` 返回 `0 errors, 0 warnings`；
- **L3**：运行 `pwsh -File tools/aot-smoke/aot-smoke.ps1` 验证 NativeAOT 发布产物无 `coreclr/hostfxr/GodotSharp.dll`、stderr 为空，并在独立 AOT exe 上验证 `--autoplay`、单机对局、LAN 双进程对局与新 `.mjr` 回放。

## 5. 判据 C1–C7

| 编号 | 判据 |
|---|---|
| C1 | 旧 15 种事件流、`RequestOpened`/`RequestClosed` 与过渡命名已彻底清除，唯一公开会话类为 `GameSession`，工厂沿用 `LocalSessionFactory` |
| C2 | 全仓源码搜索 `EventViewCore`、`LiveView`、`RequestOpened` 引用数为 0 |
| C3 | 提案 Note 已转正至 `implemented/architecture/`，被取代的旧 Note 已补双向交叉链接 |
| C4 | `docs/DESIGN.md`、`architecture.md`、`subsystems/*` 与 `specs/*` 与同构实现完全一致 |
| C5 | L1 全量构建与单元测试全绿（含适配后的既有规则回归、200 种子七端对拍、LAN 与回放金标） |
| C6 | L2 `doc-gate -Fail` 返回 `0 errors, 0 warnings` |
| C7 | L3 `tools/aot-smoke/aot-smoke.ps1` 及独立 AOT exe 单机/LAN/回放冒烟全部通过 |

## 6. 涉及文件清单

- 清理/重命名：`src/Mahjong.Session/**`、`src/Mahjong.Client/**`、`src/Mahjong.Tests/Session/**`。
- 文档与配置：`.agents/notes/**`、`docs/DESIGN.md`、`docs/architecture.md`、`docs/subsystems/*.md`、`docs/specs/*.md`、`docs/milestones/README.md`、`docs/milestones/M2.6-同构架构重构.md`、`tools/doc-gate/doc-budgets*`。
