# Agent Note: 回放文件层落 Mahjong.Session.Replay

Status: implemented — 回放文件层落在 `Mahjong.Session.Replay`：Header/Body/Index/Trailer 由 `ReplayWriter` 写出、`ReplayReader` 一次读全校验，`ReplayRecorder` 适配 `ISessionRecorder`，`--record` 走 Client 装配。

## Problem

T-1 的 `ISessionRecorder` 只有 `Write`/`Flush`/`Complete`/`Fail` 四个动作与全景 `StreamFrame`，没有任何磁盘格式：帧怎么落盘、索引怎么定位、文件怎么判完整都没有承载物。回放要能被 T-3 逐帧播放、被 T-4 金标逐字节比对，就必须先有一层只认字节的文件格式，且这层不能读墙钟、不能引用 Godot——录制时间戳、内容哈希、终态哈希都由调用方给。此外录制失败不能让对局停摆：写失败、关闭失败、打开失败都要留在对局之外可观测。

## Decision

1. 格式层落 `Mahjong.Session.Replay`，不新增工程；Header 固定段 60B、单机 Header 302B、Index 3+34n（8 局 275B）、Trailer 固定 81B 且文件末尾，全部小端、字符串 UTF-8 + u16 前缀。
2. 写侧顺序固定为「先成功落盘、再生效副作用」：批字节 `IFileSink.Write` 返回后才累计 `sha256Body` 增量、`frameCount`、Index 采样与局元数据；写失败的批不计入任何统计。这样失败文件不会出现「统计说写了、字节没写」的半状态。
3. `Abort` 仍写 Index 与 flags 为 0 的 Trailer：失败的录制文件是结构合法的「未完成回放」（可读、`IsCompleted == false`），而不是哈希损坏；只有 flush 中途半写造成的截断才归「损坏」。`ReplayRecorder` 把 `IOException`/`InvalidOperationException` 收敛为首次 `Failed` + `Abort`，后续 no-op。
4. 读侧分类固定为 `ReplayErrorKind` 12 项（Truncated、Magic、FormatVersion、ProtocolVersion、RulesVersion、TrailerBounds、BodyHash、FrameCount、FrameLength、FrameType、BatchMismatch、IndexBounds），异常类型 `ReplayFormatException` 直接继承 `Exception`：.NET 10 的 `InvalidDataException` 是密封类，不能作基类。`Kind` 与消息里的 `offset=`/expected/actual 三项是唯一分类面。
5. `ReplayPaths.BuildName` 第三参取 `long createdAtUnixMs` 而非时间类型：Session 源码禁 `DateTimeOffset` token（`SessionAssemblyDependencyTests` 的禁 token 表），时间戳由 Client 以 UTC 毫秒传入，实现按 `DateTime.UnixEpoch.AddMilliseconds` 在 UTC 下格式化到秒。
6. contentHash 相等性归调用方：`ReplayHeader` 暴露 32B 原始摘要，Reader 不做内容比对，T-3 打开时与 `ContentCatalog.ContentHash` 逐字节比并自行分类 `ContentMismatch`；Reader 的拒播面只有版本、结构与未完成三类。
7. 帧面复用 T-1：只写 `Batch` 顶层帧，封包用同程序集的 `BatchFramer`（`frameCount u16` + `(type u8 + payload)[]`）；`ReplayRecorder` 跳过 `Batch` 与 `HandSync`，`0x03 Deal` 只作子帧、`0x04` 不入回放。
8. Batch 子帧没有长度前缀，Reader 用 internal `MeasureSubFramePayload` 按事件 payload 布局切分；这张布局表镜像 Session 侧编码器，是格式层唯一承认的「跨层知识副本」。

## Alternatives considered

- **JSON/MessagePack 承载回放**：T-3 要按帧边界快进与拖动，文本格式没有固定的随机访问锚点；金标也无从逐字节。定长二进制 + 81B 尾字段才能在文件末反读。
- **Reader 自己比对 contentHash 并抛 `ContentMismatch`**：内容目录归 Client 装配，Session 层不持有 `ContentCatalog`；把比对放 Reader 会让文件层反向依赖内容层，也让「内容不匹配」与「文件损坏」混成同一类失败。
- **写失败后删文件**：删除会让「失败但可用于复现」的信息消失，且写完的字节与统计口径无法同时成立；保留结构合法的未完成回放更可诊断。
- **先计数后写盘**：写抛异常时 `frameCount`/摘要/Index 已前进，失败文件会声称包含未写出的帧；先写后计数把失败批完全排除在统计外。
- **`ReplayFormatException` 继承 `InvalidDataException`**：.NET 10 该类型 sealed，继承即 CS0509；自造层级又会让调用方多一层捕获。
- **`BuildName` 直接收 `DateTimeOffset`**：Session 源码禁该 token，架构守卫会红；收毫秒既满足守卫也便于金标注入固定时间。
- **每个子帧加长度前缀**：与 `BatchFramer` 的封包格式分叉，同一批字节要在两处维护；镜像布局表虽然脆弱，但只有一处需要跟编码器同步。

## Consequences

- 失败录制文件可读且 `IsCompleted == false`，T-3 按「只播到最后一个完整局」处理；真正截断的文件由 `BodyHash`/`TrailerBounds`/`FrameLength` 分类为损坏。
- 子帧布局镜像表是维护点：Session 侧事件 payload 布局变更时，`MeasureSubFramePayload` 与读侧切分必须同批更新，否则读侧会在正确字节上抛 `BatchMismatch`。
- 写失败批不产生 Index 项与帧数，`ReplayWriteFailureTests` 用「无 Index 项、flags 0」断言之；`Close` 段抛错的文件不保证可读，只能断言 Reader 归损坏。
- contentHash 与终态哈希的比对责任在调用方（T-3 内容比对、T-4 金标比对），文件层只保证字节原样回读。
- 事实落在 `docs/milestones/M1/T-2-回放文件.md` 的 §1–§7 与 `docs/architecture.md` 的组成表/Seam；播放器与金标归 T-3/T-4。
