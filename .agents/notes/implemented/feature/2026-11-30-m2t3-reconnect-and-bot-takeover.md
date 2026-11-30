# Agent Note: M2 T-3 重连、托管与幂等实现及任务页提额

Status: implemented — 落地 M2 T-3 会话层宽限扫描/Bot 接管/交还、宿主 `Resume` 全量重放与尾部拼接、每座 256 条幂等表与 `clientSeq` 单调校验、客户端重连退避与 `SendResumeAsync`，并上调 `docs/milestones/M2/T-3-重连与托管.md` 文档预算 18432→24576。

## Problem

T-2 只交付了座位状态枚举与空壳方法（`TakeoverByBot` 允许 `Online→Bot`、无宽限到期扫描、`ResumeSeat` 不撤未到期 Bot 提交也不重置请求 deadline、`TcpSessionHost` 未消费 `Resume` 帧且 `Playing` 期断开会直接解绑座位）。此外 `T-3-重连与托管.md` 实施前已达 18387 B / 18432 B，只剩 45 B，无法在不删判据的前提下写入 `## 实施记录`。

## Decision

1. **会话层严格转移与 `Step` 最前扫描**：`GameSession.Step(tick)` 在 `_gameOver` 早退之后、`ProcessBotQueue` 与 `_scheduler.Step` 之前扫描 `Grace` 座位（`!_reconnectPending && tick >= graceDeadlineTick`）；`TakeoverByBot` 仅允许 `Grace→Bot`（`Online`/`Bot`/`Offline` 为无副作用自环，收口 `CR-M2T2-21`）；`RequestOpened` 按 `_seatStates[seat].BotDriven` 决定是否入 Bot 队列。
2. **托管交还顺序与 `ResponseWindow.ResetDeadline`**：`ResumeSeat` 仅对 `Grace`/`Bot` 生效，撤掉该座全部未到期 `BotSubmission`，经 `SessionRequestRegistry.ResetSeatDeadlines` 与 `ResponseWindow.ResetDeadline` 按语境重置超时（`Discard`/`Win` 用 `TurnTimeoutTicks`，响应窗口与抢杠用 `ResponseTimeoutTicks`），不换 `RequestId`，先重发 `RequestOpened` 再 emit `SeatStateChanged(0)`，使 `Resume` 尾部在流内严格满足「历史 → `RequestOpened` → `Online` → 权威 `Sync kind 2`」的 seq 单调序。
3. **终局 `Offline` 落点**：`GameSession.Flow` 在 `EmitGameEnded` 之前调用 `MarkAllSeatsOffline` 发射 4 条 `SeatStateChanged(3)`，保持 `GameEnded` 为流与回放录制（`RecorderFailureIsolationTests`）的最后一帧；`GameSessionRoundSettlementTests` 同步允许第 8 局 `RoundEnded` 与 `GameEnded` 同 tick 间存在终局 `SeatStateChanged`。
4. **宿主断线保留、重放门控与幂等单源**：`TcpSessionHost` 在 `Playing` 期断开时保留 `SeatDirectory` 绑定供重连（仅 `Waiting` 期 `ReconcileDirectories` 解绑），按「关连接 → `SetSeatOffline` → `LAN GRACE` + `Sync kind 2(1)`」四步定序；重连 `Hello(token≠0)` 置 `AwaitingResume` 门控实时帧并丢弃重放期命令，`Resume` 从 `GetFramesFrom(1)` 全量重放至 `snapshotLastSeq` 后交还并补发权威 `Sync 2(0)`；`NetworkSessionAdapter` 为每座维护 256 容量 FIFO 幂等桶与不随重连清零的 `lastAcceptedClientSeq`（`TcpSessionHost` 在装配适配器后关闭 `CommandIngress` 的重复表，消除双表漂移）。
5. **任务页提额**：`docs/milestones/M2/T-3-重连与托管.md` 上限由 18432 提至 24576（`doc-budgets.json` 与 `doc-budgets-baseline.txt` 同批同值），并登记本篇（8192）。

## Alternatives considered

- **把 `MarkAllSeatsOffline` 放在 `CompleteRecording` 之后**：会导致全景流 `LastSeq` 比录制帧数多 4，破坏 `RecorderFailureIsolationTests` 的「全景流帧数等于录制帧数」不变式；放在 `EmitGameEnded` 之前可同时保住终局 `Offline` 广播与 `GameEnded` 末帧契约。
- **在 `CommandIngress` 与 `NetworkSessionAdapter` 同时保留幂等表**：`CommandIngress` 无每座 256 上限与终局清桶语义，会遮蔽适配器的淘汰与 `clientSeq` 校验；改由适配器作运行时唯一权威、`CommandIngress` 保留可选开关供既有单测使用。
- **把 `T-3` 实施记录下沉到外部文件**：违背「任务页是判据与实施记录唯一落点」的里程碑约定，因此采用最小幅提额（18432→24576）。

## Consequences

- T-3 的 C1–C10 全部在 L1 自动化测试（`src/Mahjong.Tests/Session/Reconnect/` 13 文件 25 例）与全量单测中验证通过。
- `ReconnectBackoff` 与 `LanConnection.SendResumeAsync`/`initialClientSeq` 已就绪，供客户端断线自动重连调度与 T-5 两机手工链消费；变异条目 `ML-257`…`ML-264` 登记为「未跑」。
