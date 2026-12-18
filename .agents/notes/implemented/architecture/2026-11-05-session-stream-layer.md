# Agent Note: SessionStream 流层落 Mahjong.Session

Status: implemented — 流层落在 `Mahjong.Session.Stream`，`SessionEventBuffer` 改为源序列 + 按流懒编码，`GameSession` 暴露 `Streams`/`ReplayId`/`AttachRecorder`。（已被 [2026-12-01-sgs-isomorphic-flow-refactor.md](2026-12-01-sgs-isomorphic-flow-refactor.md) 替代：旧 15 事件流已由 `Mahjong.Session.Sync` 四类原语与 `SyncStreamHub` 取代）

## Problem

M0.2 的事件面是单缓冲：`SessionEventBuffer` 在 `Drain` 时按 viewer 编码 payload 并清空，一次消费后不可整场重放，也没有 per-viewer 游标；可见性判据散在各编码分支里（viewer 等于座位或 255），没有单一谓词；没有录制接口，全景录制与回放都无处接线；事件面缺少稳定的「流」概念，M2 观战、T-2 writer 与 T-3 播放器各要一份适配。

## Decision

1. 流层落 `Mahjong.Session.Stream`，不新增工程；`Mahjong.Core` 不引用它，流层不读墙钟、不引用 Godot。
2. 公开面恰 7 个类型：`StreamEventKind`、`StreamFrame`、`StreamVisibility`、`VisibilityPolicy`、`ISessionStream`、`ISessionStreamFactory`、`ISessionRecorder`；其余 7 个类型 internal。
3. `SessionEventBuffer` 持整场源序列（`StreamSourceEvent`，`Add` 分配全局 `Seq` 从 1）；6 条流（4 座 + 观战 + 全景）首次 `Drain`/`GetFramesFrom` 时按 `VisibilityPolicy` 编码并逐流缓存整场；工厂由缓冲构造时装配并持有，`GameSession.Streams` 委托。
4. 可见性唯一判据 `VisibilityPolicy.CanSeeTileOf`，只在 `Deal`/`HandSync`/`Drew` 三条编码分支使用，不出现 `255` 字面量。
5. `DrainEvents` 每 viewer 一个 `lastDrainedSeq` 游标（0–3 走座位流、255 走全景流），同 viewer 二次为空，跨 viewer 独立；非法 viewer 校验先于未启动判断。
6. 录制只接全景流：`AttachRecorder(ISessionRecorder, string)` 仅 `Start` 前一次；`Write`/`Flush`/`Complete` 异常在会话侧捕获、停录并调一次 `Fail`，不改 `Step`/`Submit` 返回值与局面；收尾顺序 `EmitGameEnded` → `StateHash.Compute` → `Complete`。
7. Batch 封包是 internal `BatchFramer`（`frameCount u16` + `(type u8 + payload)[]`），不占 seq，`StreamFrame.Kind` 永不等于 `Batch`。

## Alternatives considered

- **新建 `Mahjong.Stream` 工程**：多一条程序集边界与依赖方向要守，而流层只依赖 Core 与会话侧事件，留在 `Mahjong.Session` 足够。
- **流层落 `Mahjong.Core`**：Core 不持有会话事件种类，放 Core 会让流层反向依赖会话语义。
- **客户端过滤可见性**：每个消费者各写一份判据，服务端观战与重连无从复用，且私密牌面会先过网络。
- **emit 即 6 流全量编码**：编码成本按流数放大，未消费流也付代价；懒编码让未消费流零编码，录制在装配时增量编码。
- **保留 M0.2 的破坏性单缓冲**：一次消费后不可重放，整场保留与历史读取都无从成立。
- **新增 `Sync` 帧承载庄家/鬼牌/座位/马**：现协议已由 `RoundStarted`/`SeatStateChanged`/`HorseRevealed` 覆盖，新增帧要改 `protocolVersion`。

## Consequences

- T-2 的 writer 复用 `ISessionRecorder` 四方法与 `BatchFramer` 的封包格式；T-3 复用 `StreamFrame` 与全景口径；M2 观战复用座位/观战流。
- 6 条流各持整场 payload 副本，量级约 1.0MB/会话（8 局约 2400 帧、每帧约 72B）；会话间零共享可变状态。
- 事实落在 `docs/architecture.md` 的 Seam、`docs/subsystems/session.md` 事件流与 `docs/specs/protocol.md` §0/§3；版本常量落 `Mahjong.Core.Protocol`。
- `DrainEvents` 由破坏性单缓冲改为每 viewer 游标，既有 `EventBufferLifecycleTests`/`EventConsumptionTests` 两条断言随语义改。
