# 回放文件格式（.mjr，v2）

回放文件格式契约，改格式需 Note + `formatVersion` 递增。

用途：全景同构回放（赛后播放与确定性审计），不是网络协议。

## 1. 文件

- 扩展名 `.mjr`；文件名 `{yyyyMMdd-HHmmss}-{roomId}-{replayId}.mjr`。
- 单机：roomId = `local`；局域网：roomId = `lan` 或 `lan{roomCode}`；公网：roomId = `online`、`online{roomCode}` 或 6 位房间码（兼容既有 `server-{id}.mjr`）；replayId = 16 位小写 hex（随机/时间派生）。
- 全部小端；字符串 UTF-8（u16 长度前缀）；magic ASCII。

## 2. Header

| 字段 | 类型 | 说明 |
|---|---|---|
| magic | 4B | `MJR1` |
| formatVersion | u16 | 2 |
| protocolVersion | u16 | 4（当前 `ProtocolVersion.Value`） |
| rulesVersion | u16 | 7（当前 `RulesVersion.Value`） |
| contentHash | 32B | 内容哈希原始字节 |
| tickRate | u8 | 10 |
| seed | i64 | 审计用，不参与播放重建 |
| createdAtUnixMs | i64 | 创建时间 |
| playerCount | u8 | 4 |
| seats | 变长 | 每座：seatId u8、tokenHash 32B、nameLen u16 + UTF8、avatarId u16、isBot u8 |
| settings | 变长 | settingsCount u16，随后每项 keyLen u16 + UTF8 key + valLen u16 + UTF8 val |

## 3. Body

`frame[]`：每顶层帧 = `u32 length + u8 type + payload`；**length = type + payload 字节数（不含 length 本身）**。

| type | 名称 | payload |
|---|---|---|
| 0x01 | SyncBatch | 18B 批头 `[i64 authorityTick][i64 seqBase][u16 count]` + `count` 条 `SyncBatchRecord`（同 [protocol §3](protocol.md#3-命令与同构同步批)） |

- 录制只接 `SyncStreamHub` 全景流（255）：同一 `authorityTick` 的记录合并写入一个 `0x01 SyncBatch` 顶层帧；跳过 `SeatControlKind.UiAttachMode` 控制帧、保留托管 `SeatControlKind.SeatState` 变更。
- 禁止在 Body 中写入 `ZoneKind.Wall` 的 `CardReveal` 记录（牌墙未摸牌序不落盘）；校验器遇到 `ZoneKind.Wall` 揭示立即报 `WallTileForbidden`。
- 二进制布局由 `SyncBatchCodec` 手写编解码，不使用 JSON/MessagePack/反射。

## 4. Index 与 Trailer

Index 位于 Body 之后、Trailer 之前：

- `roundsCount u8`；每项：`roundNo u8、startTick i64、firstFrameOffset u64、winnerSeat i8(-1=流局)、scoreDelta i32[4]`。
- `checkpointsCount u16`；当前固定为 0；每项：`tick i64、byteOffset u64`。
- `indexOffset u64`（相对文件头）与 `indexLength u32` 放在 Trailer，reader 从文件尾反读。

**Trailer（固定 81B，文件末尾）**：

| 字段 | 类型 |
|---|---|
| indexOffset | u64 |
| indexLength | u32 |
| frameCount | u32 |
| finalStateHash | 32B（权威终局 `StateHash.ComputePublicView(255)` 原始字节） |
| flags | u8（bit0=completed） |
| sha256Body | 32B（从 Body 起点到 Index 起点的摘要） |

## 5. 播放规则

- 只允许 `formatVersion`、`protocolVersion`、`rulesVersion` 与 `contentHash` 匹配的客户端播放；任一不匹配直接拒播并提示，不迁移、不改写文件。
- 同构重建：播放端装配全景（255）镜像 `GameSession` 与 `MirrorSyncChannel`，通过 `MirrorCatchupRunner` 喂入顶层 `SyncBatch` 内的 `SyncRecord` 推进同一份 8 局流程，不解析 `seed`；播放完终局时本地 `StateHash.ComputePublicView(255)` 与 Trailer `finalStateHash` 逐字节一致。
- 选局与拖动：从头静默重建至目标顶层帧（追帧期表现层静默），不依赖 checkpoint。
- 全景：播放器展示四家已揭示真牌面，UI 标注「全景回放」；回放只读，不产生输入。
- 未完成回放：`flags bit0=0`；播放器提示「未完成」，只播到最后一个完整局。
- 帧驱动口径：顶层帧序号从 0 递增；`Index.startTick` 记该局首顶层帧号，`firstFrameOffset` 相对 Body 起点指该局首帧 `u32 length` 字段首字节。
- settings 的 `turnTimeoutTicks` 与 `responseTimeoutTicks` 写十进制串，`rules` 写规则版本的十进制串；可选第 4 键 `roundContinueTimeoutTicks` 仅在非 0 时写入十进制串（`-1` 无限等待、`> 0` 超时 tick）。

## 6. 兼容

- `formatVersion` 不匹配（含 v1 录像）：拒绝，不做迁移。
- 新字段只能追加到 Header 末尾并提升 `formatVersion`。
