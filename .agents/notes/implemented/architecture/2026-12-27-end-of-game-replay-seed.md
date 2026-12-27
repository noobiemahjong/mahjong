# Agent Note: 协议 v4 终局下发回放种子与本地重演全景回放

Status: implemented — `ProtocolVersion` 升至 4，终局经 `SyncTag.ReplaySeed` 下发 8B 种子，全模式客户端本地重演并落盘全景 `.mjr`

## Problem

在既有的反作弊零询问同步模型中，对局期间只有房主与公网服务器能看到 `SyncStreamHub` 全景流（255）；局域网客机、公网玩家与身份盲观战都缺少他家私有 `CardReveal`，无法在本地保存全景 `.mjr`。同时单机模式此前仅在带 `--record` 参数时录制。这导致：

1. 玩家打完单机或联机对局后，本地回放库为空，必须依赖公网服务器下载自己的录像。
2. 局域网客机与观战者永远无法保留自己参与的对局回放。
3. 列表无法区分单机、局域网与公网回放来源。

## Decision

1. **协议升级（`ProtocolVersion` 3 → 4）**：`SyncTag` 新增 `ReplaySeed = 2`。权威 `GameSession` 仅在全部局结束、进入 `OnGameEnded` 之前向全部 6 条视角流公开广播一次 `SyncValue(SyncTag.ReplaySeed, unchecked((long)_replaySeed))`；对局进行中绝不下发种子。
2. **本地确定性重演（`ReplayReconstructor`）**：联机端在 `NetworkSyncChannel` 缓存本场收到的全部公开 `ActionAnswerPayload`；终局收到 `ResolvedReplaySeed` 后，客户端异步调用 `ReplayReconstructor.ReconstructToFile` 以 `seed` + `RecordedActionProxy` 在本地重演权威 `GameSession`，写出标准 v2 全景 `.mjr`，并对玩家或全知观战视角校验 `StateHash.ComputePublicView`。
3. **统一留存口径**：单机 `LocalGame` 默认自动录制到 `user://replays/`（`--autoplay` 保持仅 `--record` 时录制）；全部模式仅终局保留回放，单机未终局退出（非 `--record`）时清理临时未完成文件；本地不设自动淘汰上限。
4. **文件名区分模式（不改 `.mjr` v2 格式）**：`ReplayPaths` 按 `{yyyyMMdd-HHmmss}-{roomId}-{replayId}.mjr` 约定区分单机（`local`）、局域网（`lan` / `lan{code}`）、公网（`online` / `online{code}`，并兼容旧 `server-*` 与 6 位房码）；`LocalReplayScanner` 返回 `Mode`、`RoomCode`、`PlayerNames`、`TotalScores`、`CreatedAtUnixMs`，对不兼容文件仍尽量解码 Header 展示元数据与拒绝原因。

## Alternatives considered

- **仅房主/服务端录制**：不需要改协议，但局域网客机与公网玩家仍无法在本地自动保存自己的回放，且局域网体验不对称；放弃。
- **终局由服务端分片推送完整 `.mjr` 字节**：增加分片协议与弱网带宽开销，在已拥有确定性引擎与完整 `ActionAnswer` 的前提下不如 8B 种子简洁；放弃。
- **升 `.mjr` 格式版本写入模式字段**：需要升 `formatVersion` 并弃用更多结构契约；现有文件名 `roomId` 段已足以无损区分且不改二进制格式；放弃。

## Consequences

- `ProtocolVersion.Value` 升为 4；旧协议（v3）客户端与历史 `.mjr`（含旧金标）被版本门禁拒绝，需同步重录测试金标 `src/Mahjong.Tests/fixtures/replay/20261031.mjr`。
- `SyncBatchCodec`、`ReplaySyncCodec`、`AuthoritySyncChannel`、`MirrorSyncChannel` 均放行 `SyncTag.ReplaySeed = 2`。
- 服务端与客户端无需新增帧类型或传输通道即可让全模式、全角色获得完整全景回放。
- 后续批次将在此基础上升级回放浏览器 UI（模式筛选、删除、Range 断点续传）与播放体验（布局、副露尺寸、事件节奏、音画特效）。
