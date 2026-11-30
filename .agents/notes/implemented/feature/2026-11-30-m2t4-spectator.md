# Agent Note: M2 T-4 观战重放、只读隔离、全知解码与文档提额

Status: implemented — 完成 M2 T-4 观战中途加入全量重放、观战只读隔离、`Sync kind 2` 观战队列屏蔽、客户端全知观战解码与 `LiveView.Build(255)` 观战投影、`UI/Spectator.tscn` 占位界面，并上调 `T-4-观战.md`（18432→24576）与 `mutation-ledger.md`（86016→90112）预算。

## Problem

T-2 已交付 `SpectatorDirectory` 与握手层 `role=1` 校验，但尚缺四处运行时闭环：局中观战加入后未立即从 `GetFramesFrom(1)` 全量重放与补权威大厅态；`BroadcastSeatStateSync` 会把座位定向 `Sync kind 2` 发进观战写队列；观战发送 `Resume` 会落入 `Reject(5)` 而非直接断开不回 Reject；客户端 `LanConnection` 对全知观战仍用 `VisibilityPolicy.ForSpectator()` 解码导致手牌长度错位，且 `LiveView.Build(255)` 仍抛异常、缺少 `UI/Spectator.tscn`。同时 `T-4-观战.md`（18425/18432 B）与 `mutation-ledger.md`（84924/86016 B）已无余量写入实施记录与新增变异项。

## Decision

1. **宿主局中重放与队列隔离**：`TcpSessionHost.PumpHandshake` 在 `Playing` 期观战 `Welcome` 后直接调用 `ReplaySpectatorFromSeq1` 从 `GetFramesFrom(1)` 切片到 `snapshotLastSeq` 并补权威 `Sync kind 4`，后续实时帧同写队列续接；`BroadcastSeatStateSync` 仅向 `Seat < 4` 发送，确保 `Sync kind 2` 不进观战队列。
2. **观战只读统一门禁**：`TcpSessionHost.PumpIngress` 对 `Seat == UnboundSeat` 仅放行 `Ping` 与 `Ack`，其余帧（`Command`/`Resume`/二次 `Hello`）一律断开并记录含端点与原因的一行日志，零 `Submit`、不回 `Reject`。
3. **客户端全知解码与观战投影**：`LanConnection` 在 `SelfSeat == 255` 时读取 `Welcome.Settings["omniscientSpectator"]`，为 `1` 时选用 `VisibilityPolicy.ForPanorama()`，否则 `VisibilityPolicy.ForSpectator()`；`LiveView.Build(255)` 启用只读观战分支（不旋转、空手牌、空可用动作，身份盲 `HandTiles` 恒空、全知自然填充）；新增 `UI/Spectator.tscn`（`SpectatorBanner` + `StatusLine`，零按钮）并经 Godot MCP 核验。
4. **文档提额**：`doc-budgets.json` 与 `doc-budgets-baseline.txt` 同批上调 `T-4-观战.md`（18432→24576）、`mutation-ledger.md`（86016→90112），并登记本篇（8192）。

## Alternatives considered

- **观战局中重放复用 `PumpOutbound` 等下一拍自动追帧**：会导致局中接入首拍前无法补权威大厅态，且与 T-4 §4「Welcome 后直接重放至 `snapshotLastSeq` 并补大厅态」的时序不一致；在握手处立即重放并推进 `LastSentSeq` 最干净。
- **在客户端做二次可见性过滤**：违背 D-M2-12/C4「过滤只在流产出侧」，且全知观战需要与服务端同一策略定长解码；按 `Welcome.Settings` 选解码策略是唯一不改线上字节的方案。

## Consequences

- T-4 的 C1–C9 全部由 `src/Mahjong.Tests/Session/Spectator/` 10 个测试文件验证通过，`UI/Spectator.tscn` 经 Godot MCP 核验无误。
- `ML-265`…`ML-270` 登记为「未跑」；两机联调与全流程收口归 M2 T-5，观战成品画面归 M2.5 T-4。
