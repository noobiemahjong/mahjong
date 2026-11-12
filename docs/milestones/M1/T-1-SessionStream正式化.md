# T-1 SessionStream 正式化（实施规格）

状态：见任务表
依赖：M0.2（[T-5](../M0.2/T-5-本地会话.md)）、M0.3（[T-1 §4](../M0.3/T-1-规则表与数值定稿.md#4-事件协议回放字段总表)）
对应 master：[M1](../M1-回放与流正式化.md)
验收：L1——流层单测与既有事件测试全绿；C1–C9 全过。

## 1 类型与接口

命名空间 `Mahjong.Session.Stream`（D-M1-01：落 `Mahjong.Session`，不新增工程）；`Mahjong.Core` 不引用它，流层不读墙钟、不引用 Godot。依据：[DESIGN §6](../../DESIGN.md#6-会话流与协议)、`SessionEventBuffer`。

```csharp
namespace Mahjong.Session.Stream;

public enum StreamEventKind : byte
{
    Batch = 0x01, Deal = 0x03, HandSync = 0x04,   // Batch 仅封包；Deal/HandSync 本地专有
    RoundStarted = 0x10, TurnStarted = 0x11, Drew = 0x12, Discarded = 0x13, Meld = 0x14,
    RequestOpened = 0x15, RequestClosed = 0x16, RoundEnded = 0x17, GameEnded = 0x18,
    SeatStateChanged = 0x19, HorseRevealed = 0x1A,
}

public readonly record struct StreamFrame(long Seq, long Tick, StreamEventKind Kind, ReadOnlyMemory<byte> Payload);

public enum StreamVisibility : byte { Seat = 0, Spectator = 1, Panorama = 2 }

public sealed class VisibilityPolicy
{
    public StreamVisibility Kind { get; }
    public byte Seat { get; }                  // Seat 0–3；Spectator/Panorama 255
    public bool CanSeeTileOf(byte ownerSeat);  // Seat 同座 true；Spectator false；Panorama true
}

public interface ISessionStream
{
    VisibilityPolicy Visibility { get; }
    long LastSeq { get; }
    IReadOnlyList<StreamFrame> Drain(long fromSeqExclusive);
    IReadOnlyList<StreamFrame> GetFramesFrom(long seqInclusive);
}

public interface ISessionStreamFactory
{
    ISessionStream ForSeat(byte seat);  // 0–3；同座位同一实例，越界抛 ArgumentOutOfRangeException
    ISessionStream ForSpectator();      // 单实例，身份盲
    ISessionStream ForPanorama();       // 单实例，不过滤；录制只接它
}

public interface ISessionRecorder
{
    void Write(StreamFrame frame);
    void Flush();
    void Complete(string finalStateHash);
    void Fail(string reason);
}
```

- seq 归属：`SessionEventBuffer.Add` 一次性分配，流只读；编码后 payload 由流缓存持有、调用方不得写入；工厂与三类流的 6 个实例（4 座 + 观战 + 全景）随会话创建/丢弃，`ForSeat` 不新建流。
- `CanSeeTileOf` 只回答「该流能否看到该座位手牌的物理牌 id」，是 `Deal`/`HandSync`/`Drew` 三条编码分支的唯一判据。
- `GameSession` 增补：`Streams`（构造时装配、非 null）、`ReplayId`（空串 = 未录制）、`AttachRecorder(ISessionRecorder, string)`（仅 `Start` 前一次）；未装配即空实现。
- 协议事件 `0x1B Reveal`/`0x1C HandCount` 见 [protocol §3](../../specs/protocol.md#3-命令事件)，规格落 [M2 T-2 §6](../M2/T-2-传输与会话宿主.md#6-命令与事件下发) 与 [M2 T-4 §3](../M2/T-4-观战.md#3-可见性与流选择)；本篇 `StreamEventKind` 枚举含 §2 的 13 个事件与 `Batch`，`Reveal`/`HandCount` 不进回放 Body。

## 2 事件模型与两域映射

两域映射唯一家是 [M0.3 T-1 §4](../M0.3/T-1-规则表与数值定稿.md#4-事件协议回放字段总表)：本表在其两列基表上增 `StreamEventKind`、回放 type、本地专有三列；payload 布局以 [M0.2 T-5 §1.1](../M0.2/T-5-本地会话.md) 与前者为权威，本篇不复制。

| 本地 `SessionEventKind` | 值 | `StreamEventKind` | 协议 eventType | 回放 type | 本地专有 |
|---|---|---|---|---|---|
| `RoundStarted` | 1 | 0x10 | 0x10 | 0x10 | 否 |
| `TurnStarted` | 2 | 0x11 | 0x11 | 0x11 | 否 |
| `Deal` | 3 | 0x03 | — | — | 是 |
| `HandSync` | 4 | 0x04 | — | — | 是 |
| `Drew` | 5 | 0x12 | 0x12 | 0x12 | 否 |
| `Discarded` | 6 | 0x13 | 0x13 | 0x13 | 否 |
| `Meld` | 7 | 0x14 | 0x14 | 0x14 | 否 |
| `RequestOpened` | 8 | 0x15 | 0x15 | 0x15 | 否 |
| `RequestClosed` | 9 | 0x16 | 0x16 | 0x16 | 否 |
| `RoundEnded` | 10 | 0x17 | 0x17 | 0x17 | 否 |
| `GameEnded` | 11 | 0x18 | 0x18 | 0x18 | 否 |
| `SeatStateChanged` | 12 | 0x19 | 0x19 | 0x19 | 否 |
| `HorseRevealed` | 13 | 0x1A | 0x1A | 0x1A | 否 |
| `Reveal`（M2） | — | 0x1B | 0x1B | — | 否（M2） |
| `HandCount`（M2） | — | 0x1C | 0x1C | — | 否（M2） |

表末两行为 M2 增量（`0x1B Reveal` 载荷 `seat u8, count u8, (tileId u16)[]`、`0x1C HandCount` 载荷 `seat u8, count u8`，见 protocol §3）；不进回放 type，回放 Body 仍为 13 个 M1 事件类型。

- 本地专有：`Deal`/`HandSync` 占 `0x01`–`0x0F` 区，本机流保留（座位流首帧要起手牌，`HandSync` 保留编解码），协议与回放顶层帧不写；全景回放需 `Deal` 重建起手牌，按 D-M1-16 只写在全景录制的 Batch 子帧（仅全景、仅 Batch 内、不写顶层 `0x03`），不改 `replay-format` 表，差异记 `CR-M1SPEC-5`（T-4 收口注记）。
- Batch 只封包、不占 seq：`frameCount u16 + (type u8 + payload)[]`，`frameCount` 为同 tick 子帧数；`StreamFrame.Kind` 永不等于 `Batch`。
- 同 tick 帧 Seq 连续；`RequestClosed` 先于动作恢复后的 `Discarded`/`Meld`/`Drew`（`IRequestRegistry.BeginTick` 与 `docs/subsystems/session.md` §3）。
- `HorseRevealed = 0x1A`（本地 13），两域同值，eventType 末位。

## 3 可见性

矩阵按事件 × 视角逐格定义；「可见」= 与全景流逐字节相同，「降级」= 只给数量或 -1。依据：D-M1-03、[DESIGN §6.4](../../DESIGN.md#64-可见性过滤规则)、`EventVisibilityTests`。末两行为 M2 增量，四流同载荷。

| 事件 | 本座流 | 他座流 | 观战流 | 全景流 |
|---|---|---|---|---|
| `RoundStarted` | 可见 | 可见 | 可见 | 可见 |
| `TurnStarted` | 可见 | 可见 | 可见 | 可见 |
| `Deal` | 真值 | 降级 2B | 降级 2B | 真值 |
| `HandSync` | 真值 | 降级 2B | 降级 2B | 真值 |
| `Drew` | 真值 7B | 降级 7B | 降级 7B | 真值 7B |
| `Discarded` | 可见 | 可见 | 可见 | 可见 |
| `Meld` | 可见 | 可见 | 可见 | 可见 |
| `RequestOpened` | 可见 | 可见 | 可见 | 可见 |
| `RequestClosed` | 可见 | 可见 | 可见 | 可见 |
| `RoundEnded` | 可见 | 可见 | 可见 | 可见 |
| `GameEnded` | 可见 | 可见 | 可见 | 可见 |
| `SeatStateChanged` | 可见 | 可见 | 可见 | 可见 |
| `HorseRevealed` | 同载荷 | 同载荷 | 同载荷 | 同载荷 |
| `Reveal`（M2） | 同载荷 | 同载荷 | 同载荷 | 同载荷 |
| `HandCount`（M2） | 同载荷 2B | 同载荷 2B | 同载荷 2B | 同载荷 2B |

- 降级：`Deal`/`HandSync` 非可见 = `seat u8, count u8` 2B（`count` 为真实张数）；`Drew` 非可见 = `seat u8, tileId i32 = -1, wallCount u16` 7B，长度不变。
- 亮手/揭示（D-M1-18）：M1 不新增亮手事件；全景全可见，座位/观战无亮手，按规则揭示归 M2（`CR-M1SPEC-7`）；`HandSync` 对非本座恒 2B，不承担揭示。
- 过滤位置（D-M1-03）：emit 追加未编码事件到每条流，首次 `Drain`/`GetFramesFrom` 按流策略编码并缓存；`SessionEventBuffer.Drain(viewer)` 的 drain 侧编码同属此口径。
- 请求类（D-M1-17）：`EncodeRequestOpened`/`EncodeRequestClosed` 不看 viewer，M1 广播给全部流，矩阵四列均「可见」（载荷无私密字段）；按座位私有化需拆 payload，归 M2，差异记 `CR-M1SPEC-6`。
- 一致性：三条编码分支只调 `policy.CanSeeTileOf(pending.Seat)`，不出现 `255` 字面量。

## 4 seq、批与历史

- 全局 seq（D-M1-02）：每事件一个 seq，从 1 单调递增，由 emit 分配；6 个实例同序同 seq，同一事件 `Seq` 相同而 `Payload` 可不同；`lastAckSeq` 是消费者已应用的最后 seq，流层不接收（[protocol §4](../../specs/protocol.md#4-重连)）。
- `Drain(fromSeqExclusive)`：返回 `Seq > fromSeqExclusive` 的帧，按 Seq 升序；入参为负抛 `ArgumentOutOfRangeException`；空则空列表；返回只读快照，流继续持有缓存。
- `GetFramesFrom(seqInclusive)`：含入参 seq；`seqInclusive <= 1` 即整场重放；大于 `LastSeq` 返回空列表；无破坏性。
- 保留与释放（D-M1-04）：三类流的 6 个实例各保留整场帧，M1 不做磁盘 spool；释放随会话丢弃；存活期内 `LastSeq` 只增不减。
- 内存量级：8 局 × 300 帧 ≈ 2400 帧、每帧约 72B → 单流 ≈ 173KB，单机 2 流 ≈ 0.35MB，满编 6 流 ≈ 1.0MB；对照 [M0.2 §结果](../M0.2-单机可玩闭环.md#结果) 的连续两场 8 局托管堆峰值 93419912 → 85283528 B 无风险。

## 5 录制接口与终态哈希

- 签名即 §1 的 `ISessionRecorder`：`Write` 追加一帧（仅全景流帧、`Kind != Batch`）；`Flush` 落盘；`Complete(string)` 收 64 字符小写 hex，写 Trailer 前按 hex 解码为 32B（`flags.bit0 = 1`）并关闭；`Fail(reason)` 写 `flags.bit0 = 0`、保留已写帧与装配的 `replayId` 并关闭。
- 装配：宿主在 `Start` 前 `AttachRecorder(recorder, replayId)`，`replayId` 为 16 位小写 hex（[replay-format §1](../../specs/replay-format.md#1-文件)）且与文件名同源（T-2）；录制器只接全景流，全景不过滤，Body 的 `Deal`/`Drew` tileId 全为真值（[replay-format §3](../../specs/replay-format.md#3-body)），payload 不得跨流复用。
- 收尾（`RunGameLoop` 末 tick，D-M1-15）：① `EmitGameEnded(..., _replayId)`（全景流写入 `0x18`）；② `StateHash.Compute(_state)` 得 `finalStateHash`；③ `recorder.Complete(finalStateHash)`（失败处置见下条）。故 Body 含 `0x18 GameEnded`（`replay-format §3` 列出的类型）。
- `GameEnded` payload 长度 = `4×i32(16) + ranking u8[4] + replayIdLen u8 + replayId UTF-8` = **21 + UTF-8 字节数**：未录制（空 `replayId`）21B，已录制（16 位 hex，含 `Complete` 失败）37B；前缀是唯一判据，reader 按前缀读，禁硬编码。
- 金标：三个 `GameEnded` 保留（21B 空、23B `ab`、27B 多字节）；新增 16 hex → 37B 且前缀 `0x10`。
- 写盘失败隔离（D-M1-13）：`Write`/`Flush`/`Complete` 异常在会话侧捕获，不推进局面、不改 `Step`/`Submit` 返回值，只置停录标志；`GameEnded.replayId` 保持装配值，完成标志只在 Trailer `flags.bit0`。

## 6 与既有会话层的关系

- 改造（D-M1-01）：`SessionEventBuffer` 由「单缓冲 + Drain 编码」改为「emit 追加源序列 + 三类流首次消费时编码并缓存」；共享未编码 `PendingEvent`（含 tileIds），已编码 payload 按流复制、未消费零拷贝。
- `DrainEvents(viewer)` 兼容：0–3 → 座位流，255 → 全景流；每 viewer 一个 `lastDrainedSeq` 游标（替代 M0.2 T-5 §1.2 D7–D9 的「无 per-viewer 游标」），语义与 `GameSession.DrainEvents` 一致（同 viewer 二次为空、seq 连续、未 Start 为空；非法 viewer 见 C8）。
- 单线程无锁：`Drain`/`GetFramesFrom`/`Write` 只在会话线程调用；会话间零共享可变状态。
- 既有测试（事件侧）：`EventBufferLifecycleTests.Drain_IsDestructive_SecondCallReturnsEmpty` 转红——`Drain(255)` 后 `Assert.Empty(Drain(0))` 改为 `Assert.Single(Drain(0))`，同 viewer 二次 `Drain(255)` 仍为空；补「`GetFramesFrom` 非破坏性」；`EventVisibilityTests` 6 Fact 补「三流并行同 Seq、payload 差异」；`EventPayloadGoldenTests` 三个 `GameEnded` 金标保留、补 16 hex 37B；`PayloadReaderTests` 补 37B 往返。
- 既有测试（集成侧）：`EventConsumptionTests.SeqIsContiguousAcrossDrainsAndDrainIsDestructive` 转红——全景排空后 `Assert.Empty(DrainEvents(0))` 改为 `Assert.Equal(collected.Count, session.DrainEvents(0).Count)`，注释「任何观察座位再 Drain 都为空」改为「各流独立消费；同 viewer 二次 Drain 为空」；补「与全景流同 Seq」；`DeterminismTests` 未装配时全字节相等、装配后注入固定 `replayId` 逐帧相等；`InvalidCommandTests` 与游标无关；`InterleavedSessionTests` 补「两会话流集合不共享」；`FourBotsMemoryBenchmarkTests` 阈值不变。

## 7 版本常量与协议落点

常量落 `Mahjong.Core.Protocol`（D-M1-09），只暴露 `const ushort`：

```csharp
namespace Mahjong.Core.Protocol;

public static class ProtocolVersion { public const ushort Value = 1; }   // 帧与包结构版本
public static class RulesVersion    { public const ushort Value = 2; }   // 规则语义版本
```

- 用途：Header 与 `Hello` 取两个 `Value`（`Welcome` 布局无版本字段，不取）；仓内只此一处定义。
- `contentHash` 取 `ContentCatalog.ContentHash`（32B 原始字节；`ContentHashHex` 为 64 个十六进制字符），真值来自 `content/manifest.json`，由 `ContentCatalog.Load` 重算校验。
- `protocol.md` 同步动作：§0 的「无 C# 常量落点」句改为指向 `ProtocolVersion`/`RulesVersion`；§3 的 `eventType` 链接指本篇 §2 与 §1 的 `StreamEventKind`。
- 不新增 Sync（D-M1-08）：庄家 = `RoundStarted.bankerSeat`、鬼牌 = `ContentCatalog.Joker`、座位 = `SeatStateChanged`、马 = `HorseRevealed`；`Sync` 帧归 M2（[protocol §3](../../specs/protocol.md#3-命令事件)）。
- 旧 `.mjr` 边界：流侧只锁 `StreamEventKind` 与 eventType 数值，不做版本判断；拒播在文件侧按 `formatVersion`/`rulesVersion`/`contentHash`（[replay-format §5](../../specs/replay-format.md#5-播放规则)），联机 `Reject(reason=1)` 独立（[protocol §2](../../specs/protocol.md#2-握手加入)）。

## 8 测试矩阵

既有测试改法见 §6。新目录 `src/Mahjong.Tests/Session/Stream/`（一类一文件，命名空间 `Mahjong.Tests.Session.Stream`）；金标逐字节手算、确定性同 seed 两遍。

| 文件 | 断言点 | 用例数 |
|---|---|---|
| `StreamSeqTests.cs` | 三流同序同 seq、seq 从 1 连续、`Drain`/`GetFramesFrom` 不丢不重 | 7 |
| `BatchFramingTests.cs` | 同 tick 合并、`frameCount` == 子帧数、`Kind != Batch` | 12 |
| `StreamVisibilityMatrixTests.cs` | 13 事件 × 4 视角逐格（C2）、`CanSeeTileOf` 与矩阵一致 | 15 |
| `StreamHistoryTests.cs` | `GetFramesFrom(1)` 覆盖整场、seq=1 重放、`Drain` 起点排他 | 7 |
| `RecorderFailureIsolationTests.cs` | `Complete` 失败 → `replayId` 保持装配值 + `GameEnded` 37B + `flags.bit0 = 0` 且对局继续、`Write` 异常不改 Step 结果 | 6 |
| `StreamRetentionTests.cs` | 整场帧保留、`LastSeq` 与释放语义、两会话不共享 | 3 |

`StreamSurfaceTests.cs`（7 例）覆盖 C1/C3/C7 的公共面/常量/命名空间判据；新目录合计 57 例。

## 9 判据与实施前置

| 编号 | 判据（可脚本核） |
|---|---|
| C1 | §2 表 15 行（13 个 M1 事件 + 2 个 M2 增量行）；`StreamEventKind` 13 个事件成员 + `Batch`；本地专有恰 2 行（`Deal=0x03`、`HandSync=0x04`）；M2 增量行回放 type 为 `—` |
| C2 | §3 矩阵 15 行 × 4 视角零空格（含 2 个 M2 增量行，四列同载荷）；`Deal`/`HandSync`/`Drew` 与 §1 `CanSeeTileOf` 一致 |
| C3 | `Mahjong.Session.Stream` 下 7 个公开类型；`namespace Mahjong.Core.Stream` 零命中 |
| C4 | 每事件一个 seq、三流同 seq；`Drain(n)` 全为 `Seq > n`、`GetFramesFrom(n)` 含 `Seq == n` |
| C5 | Batch = `frameCount u16 + (type u8 + payload)[]`；`frameCount` == 子帧数；`Batch` 不进 `Kind` |
| C6 | 顺序 `EmitGameEnded` → `StateHash.Compute` → `Complete`；Body 含 `0x18`；成功（已录制）`GameEnded` 37B 且 `replayId == ReplayId`；失败时 Trailer `flags.bit0 = 0`、Body 的 `0x18` 仍 37B 且 `replayId` 为装配值，对局仍到 `IsGameOver` |
| C7 | `ProtocolVersion.Value == 1`、`RulesVersion.Value == 2`，均 `const ushort` 且在 `Mahjong.Core.Protocol` |
| C8 | `DrainEvents(0–3/255)` 与对应流同 seq 同 payload；非法 viewer 抛 `ArgumentOutOfRangeException`（先于未启动判断） |
| C9 | 6 个实例整场帧全保留、`GetFramesFrom(1)` 覆盖 8 局、内存守卫不报增长、无磁盘 spool 路径 |

- 实施前置：T-2 引用本篇 §1 的 `ISessionRecorder` 四方法与 §7 两个常量类；常量与 `StreamEventKind` 可先落；T-3 依赖 §2 的 Batch 子帧类型与 §3 的全景口径；顺序 §1 → §4 → §5 → T-2 → T-3。

## 实施记录

日期：2026-11-05。强度 L1（`dotnet build -warnaserror` + 全量单测）+ L2（doc-gate）。

实际改动（文件级）：

- 代码（`src/Mahjong.Core/Protocol/`）：新增 `ProtocolVersion.cs`、`RulesVersion.cs`，各暴露 `public const ushort Value`（1 / 2）。
- 代码（`src/Mahjong.Session/Stream/`，14 个新文件）：公开面 7 类型 `StreamEventKind`、`StreamFrame`、`StreamVisibility`、`VisibilityPolicy`、`ISessionStream`、`ISessionStreamFactory`、`ISessionRecorder`；internal 7 类型 `IStreamEventSource`、`StreamSourceEvent`、`SessionStream`、`SessionStreamFactory`、`BatchFramer`、`StreamKindMap`、`StreamPayloadEncoder`。
- 代码（`src/Mahjong.Session/`，3 文件改造）：`SessionEventBuffer.cs`（源序列 + 懒编码缓存 + 每 viewer 游标 + 全景录制增量）、`GameSession.cs`（`Streams`/`ReplayId`/`AttachRecorder` 与录制失败隔离）、`GameSession.Flow.cs`（收尾顺序 `EmitGameEnded` → `StateHash.Compute` → `CompleteRecording`）。
- 测试（`src/Mahjong.Tests/Session/Stream/`，7 个新文件 57 例）：`StreamSeqTests`、`BatchFramingTests`、`StreamVisibilityMatrixTests`、`StreamHistoryTests`、`RecorderFailureIsolationTests`、`StreamRetentionTests`、`StreamSurfaceTests`；`Session/Support/` 新增 `FakeSessionRecorder`、`FakeStreamSource`、`StreamTestData`。
- 测试（既有 7 文件）：`EventBufferLifecycleTests`、`EventVisibilityTests`、`EventPayloadGoldenTests`、`PayloadReaderTests`、`EventConsumptionTests`、`DeterminismTests`、`InterleavedSessionTests`；两条破坏性断言改为每 viewer 语义（`EventBufferLifecycleTests`、`EventConsumptionTests`），七个文件各增 1 例（`EventConsumptionTests` 另在原方法内追加逐帧比对与 viewer 1–3 的 DrainEvents 载荷级断言）。
- 文档与登记：`docs/specs/protocol.md` §0/§3、`docs/architecture.md` Seam 与组成表、`docs/subsystems/session.md` 计数与流层事实、本篇 §8 与本节、`docs/milestones/M1-回放与流正式化.md` 状态与开始日期、`docs/milestones/README.md` M1 行、两篇 Note、`docs/reference/mutation-ledger.md` ML-160…164、`tools/doc-gate/doc-budgets.json` 与 `doc-budgets-baseline.txt`。

验证（真跑，2026-11-05）：

| 命令 | 退出码 | 计数 |
|---|---|---|
| `dotnet build Mahjong.sln -warnaserror -v q --nologo` | 0 | 0 警告 / 0 错误 |
| `dotnet test Mahjong.sln --no-build --nologo` | 0 | 通过 1254 / 失败 0 / 跳过 0 / 9 s；基线 1190，净增 64（57 新 + 7 既有文件新增） |
| `pwsh -File .agent-work/m1t1/check-U1.ps1` | 0 | 9 条结构断言 PASS |
| `pwsh -File .agent-work/m1t1/check-U2.ps1` | 0 | 7 条结构断言 PASS |
| `pwsh -File .agent-work/m1t1/check-U3.ps1` | 0 | 11 条结构断言 PASS |
| `pwsh -File tools/doc-gate/doc-gate.ps1 -Fail` | 0 | 141 files / 0 errors / 24 warnings |

与计划的差异：

- 流工厂改由 `SessionEventBuffer` 构造时装配并持有，`GameSession.Streams` 委托；公开面与 6 流同源语义不变（S12）。
- 全景录制在装配录制器时于 emit 侧增量编码并立即 `Write`，座位/观战流仍首次 `Drain`/`GetFramesFrom` 时编码（S1）。
- `Flush` 挂在每个产生录制帧的 `Step` 末，规格 §5 未写调用时点，按逐 Step 有界落盘（S3）。
- `StreamSurfaceTests` 是 §8 六文件之外的公共面文件，覆盖 C1/C3/C7 的命名空间与常量判据。

遗留与承接：

- C6 的 Trailer `flags.bit0` 由 T-2 的 writer 承载；T-1 层可观测等价是 `Fail` 恰一次、`Complete` 未被接受、`GameEnded` 37B 且 `replayId` 保持装配值。
- `ReplayWriter`/`ReplayReader`、播放器、金标回放与 AOT 冒烟归 T-2/T-3/T-4；`CR-M1SPEC-3/5/6/7` 的注记归 T-4 收口。
- 变异 ML-160…164 只登记、结果「未跑」。
