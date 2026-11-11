# 子系统：回放

> 本页只写类型、语义与契约；录制与播放的流程见 [architecture](../architecture.md)，字节布局见 [replay-format](../specs/replay-format.md)，可复制命令见 [cookbook/replay](../cookbook/replay.md)。命名空间 `Mahjong.Session.Replay`，依赖 `Mahjong.Core` 与 `Mahjong.Session.Stream`，不引用 Godot 与网络。

## 1. 类型

| 类型 | 种类 | 契约 |
|---|---|---|
| `ReplayFormat` | `static class` | 布局常量与三个 settings 键名的唯一来源；全部小端，字符串 UTF-8 + u16 字节长度前缀。 |
| `ReplayHeader` | `sealed class` | 固定段 + 四座 + settings 变长段；`FormatVersion` 恒为 `ReplayFormat.Version`，`EncodedLength` 即 Body 起点。 |
| `ReplaySeatInfo` | `readonly record struct` | `SeatId`、`TokenHash`（32B）、`Name`、`AvatarId`、`IsBot`；`SeatId` 等于数组下标。 |
| `ReplaySettingsEntry` | `readonly record struct` | `Key`、`Value` 两个 UTF-8 串；最多三键，键不重复、按固定序出现。 |
| `ReplayRound` | `readonly record struct` | `RoundNo`（1–8）、`StartTick`（局首顶层帧号）、`WinnerSeat`（-1 为流局）、`ScoreDelta`（四座净变化）。 |
| `ReplayFrame` | `readonly record struct` | `FrameIndex`（顶层帧号，同批子帧共享）、`Kind`、`Payload`（不含长度与类型前缀）；`Batch` 已展开，`Kind` 不出现 `Batch`/`HandSync`。 |

## 2. 错误分类

- `ReplayErrorKind`：结构校验的 12 项分类——`Truncated`、`Magic`、`FormatVersion`、`ProtocolVersion`、`RulesVersion`、`TrailerBounds`、`BodyHash`、`FrameCount`、`FrameLength`、`FrameType`、`BatchMismatch`、`IndexBounds`；数值只在进程内使用、不落盘。
- `ReplayFormatException`：`sealed` 异常，`Kind` 给分类，消息统一带 `offset=` 与 expected/actual 定位项；`At(...)` 按定位项构造；调用方只按本类型与 `Kind` 分类，不据此改写文件。
- `ReplayRejectionKind`：拒播分类 `Unreadable`、`Format`、`ProtocolVersion`、`RulesVersion`、`ContentHash`。
- `ReplayRejectedException`：`sealed` 异常，公开 `Kind` 与 `Detail`；`ReplayErrorKind` 的 `ProtocolVersion`/`RulesVersion` 单列，其余（含 `FormatVersion`）归 `Format`。

## 3. 写入与录制

- `ReplayWriter`（`sealed`、`IDisposable`）：`Create(string path, ReplayHeader header)` 与 `Create(IFileSink sink, ReplayHeader header)` 创建即写出 Header；`Append(StreamFrame)` 对 `Batch`/`HandSync` 抛 `ArgumentException`、对非 `Open` 状态抛 `InvalidOperationException`；`Close(string finalStateHash)` 与 `Close(IReadOnlyList<ReplayRound> rounds, string finalStateHash)` 写 Index 与 Trailer，终态哈希取 64 位小写 hex，`rounds` 条数须等于自采样局数；`Abort(string reason)` 按失败收尾（`flags.bit0 = 0`）并吞掉写盘异常。
- `ReplayWriter` 状态机 `Open → Completed | Failed`：`Completed` 置 `flags.bit0 = 1`，重复收尾与重复 `Abort` 是无效操作，未收尾即 `Dispose` 按失败收尾。
- `ReplayRecorder`（`sealed`，实现 `ISessionRecorder`）：由 `ReplayWriter` 或 `IFileSink` + `ReplayHeader` 装配；`Writer` 暴露底层写入器，`IsFailed` 表示已进入失败收尾；`Write` 跳过 `Batch`/`HandSync`；`IOException` 与 `InvalidOperationException` 收敛为一次失败收尾，`Fail` 幂等，其后四方法跳过文件访问。
- `IFileSink`：`Write(ReadOnlySpan<byte>)` + `Flush()` 的字节出口，`IDisposable`；`FileSink`（internal）以 `FileMode.CreateNew` 打开、经 64 KiB `BufferedStream` 写、打开前经 `ReplayPaths.EnsureDirectory` 建父目录，同名文件不覆盖。
- `ReplayBinaryWriter`/`ReplayBinaryReader`（internal）：小端定长读写与 u16 长度前缀字符串的唯一实现，`ReplayHeader` 的编解码复用它们。

## 4. 读取与校验

- `ReplayReader`（`sealed`、`IDisposable`）：`Open(string path)` 以只读方式一次读全并完成 Header、Body、Index、Trailer 结构校验，失败抛 `ReplayFormatException`；只读面为 `Header`、`Rounds`、`FrameCount`（顶层帧数）、`IsCompleted`（`flags.bit0`）、`FinalStateHash`（32B，未完成收尾全 0）、`GetFramesFrom(int)`、`ReadAll()`。
- `ReplayReader.GetFramesFrom(int)` 取顶层帧号不小于入参的展开帧，负值抛 `ArgumentOutOfRangeException`；`ReadAll()` 取全部展开帧；`Header.ContentHash` 原样暴露、不比对，相等性归调用方。
- `ReplayValidation`（internal static）：`Validate(byte[])` 一次完成全部结构校验并返回 `ReplayContents`；每个失败分类只在其中一处判定，只读入参字节。
- `ReplayTrailer`、`ReplayBody`、`ReplayContents`（internal）：Trailer 反读结果（Index 定位、顶层帧数、终态哈希、完成标志、Body 摘要）、Body 展开结果（帧、顶层帧偏移、顶层帧数）与校验产物（Header、帧、局元数据、Trailer）。

## 5. 播放数据源与时钟

- `ReplaySource`（`sealed`、`IDisposable`）：`Open(string path, ContentCatalog content)` 在结构校验后按 32B `contentHash` 逐字节比对，任一失败抛 `ReplayRejectedException` 且不改写文件；只读面为 `Header`、`Rounds`、`Frames`、`FrameCount`、`TickRate`、`IsCompleted`、`LastPlayableFrame`、`RoundStartFrame(int)`、`GetFramesAt(int)`、`GetFramesFrom(int)`、`SeekToFrame(int)`。
- `LastPlayableFrame` 在正常收尾时为 `FrameCount - 1`，未完成收尾时为最后一个 `RoundEnded` 的顶层帧号（没有则为 0）；正常收尾且 `FrameCount` 为 0 时为 -1，不是合法帧号、须宿主特判。
- `SeekToFrame(int)` 把目标夹到 `[0, LastPlayableFrame]` 并返回顶层帧号不大于目标的展开帧；`GetFramesFrom(int)` 负值按 0 处理；payload 是文件字节切片、不复制；`RoundStartFrame(int)` 越界抛 `ArgumentOutOfRangeException`，局首帧号超出 int 域时 `Open` 按 `Format` 拒播。
- `ReplayClock`（`sealed`）：`ReplayClock(int tickRate)`，`MaxStepsPerFrame = 5`；只读面 `TickRate`、`FrameIndex`、`Speed`、`IsPlaying`，方法 `Play`、`Pause`、`Toggle`、`SetSpeed(double)`、`Advance(double)`、`MoveTo(int)`；倍速白名单 0.5、1、2、4、8，其余 `SetSpeed` 返回 false 且不改 `Speed`；`Advance` 对负值抛 `ArgumentOutOfRangeException`、返回 0 至 5 步；`MoveTo` 负值夹到 0。
- `ReplayClock` 不持有帧数据、不认识 `ReplaySource`、不引 Godot；帧率与累计口径由调用方按 `TickRate × Speed` 决定。

## 6. 路径与命名

- `ReplayPaths`（`static`）：`Resolve(string? explicitDirectory = null)` 按环境变量 `MAHJONG_REPLAY_DIR`、显式目录、程序基目录下的 `replays`、当前工作目录下的 `replays` 依次取值，返回绝对目录且不建目录；`EnsureDirectory(string directory)` 建目录并返回绝对路径。
- `BuildName(string roomId, string replayId, long createdAtUnixMs)` 拼 `{yyyyMMdd-HHmmss}-{roomId}-{replayId}.mjr`：`roomId` 为 1–32 位小写字母或数字、`replayId` 为 16 位小写 hex，格式不符抛 `ArgumentException`；`NewReplayId()` 返回 16 位小写 hex，不读时钟。
- 常量：`Extension`、`DirectoryName`、`SinglePlayerRoomId`、`ReplayIdLength`、`EnvironmentVariable`。
