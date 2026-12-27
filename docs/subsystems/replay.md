# 子系统：回放

> 本页只写类型、语义与契约；录制与播放流程见 [architecture](../architecture.md)，字节布局见 [replay-format](../specs/replay-format.md)，可复制命令见 [cookbook/replay](../cookbook/replay.md)。命名空间 `Mahjong.Session.Replay`，依赖 `Mahjong.Core` 与 `Mahjong.Session.Sync`，不引用 Godot 与网络。

## 1. 类型

| 类型 | 种类 | 契约 |
|---|---|---|
| `ReplayFormat` | `static class` | 布局常量与三个 settings 键名的唯一来源；`Version = 2`，顶层帧标记 `SyncBatchFrameType = 0x01`；全部小端，字符串 UTF-8 + u16 长度前缀。 |
| `ReplayHeader` | `sealed class` | 固定段（60B）+ 四座 + settings 变长段；`FormatVersion` 恒为 2，`EncodedLength` 即 Body 起点。 |
| `ReplaySeatInfo` | `readonly record struct` | `SeatId`、`TokenHash`（32B）、`Name`、`AvatarId`、`IsBot`；`SeatId` 等于数组下标。 |
| `ReplaySettingsEntry` | `readonly record struct` | `Key`、`Value` 两个 UTF-8 串；最多三键（`rules`、`turnTimeoutTicks`、`responseTimeoutTicks`），按固定序出现。 |
| `ReplayRound` | `readonly record struct` | `RoundNo`（1–8）、`StartTick`（局首顶层帧号）、`WinnerSeat`（-1 为流局）、`ScoreDelta`（四座净变化）。 |
| `ReplayFrame` | `readonly record struct` | `FrameIndex`（顶层帧号，同批记录共享）、`AuthorityTick`（批头权威 tick）、`Record`（展开后的 `SyncRecord`）。 |

## 2. 错误分类

- `ReplayErrorKind`：结构校验分类——`Truncated`、`Magic`、`UnsupportedVersion`、`ProtocolVersion`、`RulesVersion`、`TrailerBounds`、`BodyHash`、`FrameCount`、`FrameLength`、`FrameType`、`BatchMismatch`、`IndexBounds`、`WallTileForbidden`；数值只在进程内使用、不落盘。
- `ReplayFormatException`：`sealed` 异常，`Kind` 给分类，消息统一带 `offset=` 与 expected/actual 定位项；调用方只按本类型与 `Kind` 分类，不据此改写文件。
- `ReplayRejectionKind`：拒播分类 `Unreadable`、`Format`、`ProtocolVersion`、`RulesVersion`、`ContentHash`。
- `ReplayRejectedException`：`sealed` 异常，公开 `Kind` 与 `Detail`；`ProtocolVersion`/`RulesVersion` 单列，其余（含 `UnsupportedVersion`）归 `Format`。

## 3. 写入与录制

- `ReplayWriter`（`sealed`、`IDisposable`）：`Create(string path, ReplayHeader header)` 与 `Create(IFileSink sink, ReplayHeader header)` 创建即写出 Header；`Append(long authorityTick, in SyncRecord record)` 按 `authorityTick` 聚批写 `0x01 SyncBatch`，禁止写入 `ZoneKind.Wall` 揭示记录，对非 `Open` 状态抛 `InvalidOperationException`；`MarkRoundStarted`/`MarkRoundEnded` 记录局首偏移与结算元数据；`Close(string finalPublicStateHash)` 写 Index 与 81B Trailer（`flags.bit0 = 1`）；`Abort(string reason)` 按失败收尾（`flags.bit0 = 0`）并吞掉写盘异常。
- `ReplayWriter` 状态机 `Open → Completed | Failed`：重复收尾与重复 `Abort` 是无效操作，未收尾即 `Dispose` 按失败收尾。
- `ReplayRecorder`（`sealed`，实现 `ISyncRecorder`）：挂接 `SyncStreamHub` 全景流（255）；跳过 `SeatControlKind.UiAttachMode` 控制帧、保留托管 `SeatControlKind.SeatState` 变更；`IOException` 与 `InvalidOperationException` 收敛为一次失败收尾，`Fail` 幂等，绝不中断对局。
- `IFileSink`：`Write(ReadOnlySpan<byte>)` + `Flush()` 的字节出口，`IDisposable`；`FileSink`（internal）以 `FileMode.CreateNew` 打开、经 64 KiB `BufferedStream` 写、打开前经 `ReplayPaths.EnsureDirectory` 建父目录，同名文件不覆盖。

## 4. 读取与校验

- `ReplayReader`（`sealed`、`IDisposable`）：`Open(string path)` 以只读方式一次读全并完成 Header、Body、Index、Trailer 结构校验，失败抛 `ReplayFormatException`；只读面为 `Header`、`Rounds`、`FrameCount`（顶层帧数）、`IsCompleted`（`flags.bit0`）、`FinalStateHash`（32B，即 `StateHash.ComputePublicView(255)`，未完成收尾全 0）、`GetFramesFrom(int)`、`ReadAll()`。
- `ReplayValidation`（internal static）：`Validate(byte[])` 一次完成全部结构校验并返回 `ReplayContents`，严格校验顶层帧标记 `0x01`、批内记录数、`SyncBatchCodec` 字节布局以及禁止牌墙揭示规则。

## 5. 同构播放数据源与时钟

- `ReplaySource`（`sealed`、`IDisposable`）：`Open(string path, ContentCatalog content)` 在结构校验后按 32B `contentHash` 逐字节比对，任一失败抛 `ReplayRejectedException` 且不改写文件；只读面为 `Header`、`Rounds`、`Frames`、`FrameCount`、`TickRate`、`IsCompleted`、`LastPlayableFrame`、`RoundStartFrame(int)`、`GetFramesAt(int)`、`GetFramesFrom(int)`、`SeekToFrame(int)`。
- 全景同构重建：播放端用 `LocalSessionFactory.CreateMirror` 装配全景（255）镜像 `GameSession` + `MirrorSyncChannel`，通过 `MirrorCatchupRunner` 逐顶层帧或选局/拖动快进喂入 `ReplayFrame.Record`，直接经 `TableViewProjection.Project` 投影四家真牌面；无需独立事件累积内核，播放完终局时 `StateHash.ComputePublicView(session.State, 255)` 与 Trailer `FinalStateHash` 逐字节一致。
- `LastPlayableFrame` 在正常收尾时为 `FrameCount - 1`，未完成收尾时为最后一个完整局结束帧（没有则为 0）；正常收尾且 `FrameCount` 为 0 时为 -1。
- `ReplayClock`（`sealed`）：`ReplayClock(int tickRate)`，`MaxStepsPerFrame = 5`；倍速白名单 0.5、1、2、4、8，不持有帧数据、不引 Godot。

## 6. 路径与命名

- `ReplayPaths`（`static`）：`Resolve(string? explicitDirectory = null)` 按 `MAHJONG_REPLAY_DIR`、显式目录、程序基目录下 `replays`、当前工作目录下 `replays` 依次取值；`EnsureDirectory` 建目录并返回绝对路径；`BuildLanRoomId`/`BuildOnlineRoomId`/`InferMode` 按文件名区分单机、局域网与公网模式（`ReplayMode`）。
- `ReplayReconstructor`（`static`）：`ReconstructToFile(...)` 结合终局下发的 `SyncTag.ReplaySeed` 与对局期间收集的 `ActionAnswerPayload` 序列，用确定性权威会话与 `RecordedActionProxy` 在本地重演整场对局并原子写出标准全景 v2 `.mjr`（可选校验终态公开哈希）。
- `LocalReplayScanner`（`static`）：`Scan`/`InspectFile` 扫描 `*.mjr` 并返回含 `Mode`、`RoomCode`、`PlayerNames`、`TotalScores`、`CreatedAtUnixMs` 的 `ReplayListItem`；不兼容文件仍尝试解码 Header 展示元数据与拒绝原因。
- `BuildName(string roomId, string replayId, long createdAtUnixMs)` 拼 `{yyyyMMdd-HHmmss}-{roomId}-{replayId}.mjr`；`NewReplayId()` 返回 16 位小写 hex，不读时钟。
