# Agent Note: 修复联机终局本地回放重建漂移并统一回放 ID

Status: implemented — `ReplayReconstructor` 保留原始 `RoundContinueTimeoutTicks` 消除多局 `_decisionId` 错位；服务端与客户端基于 `(seed, roomCode)` 确定性派生同一 `replayId`

## Problem

玩家打完公网联机对局后，打开「本地回放 → 公网」列表为空，只能从「服务器回放」重新下载。排查发现两处缺陷：

1. **多局重演静默失败**：公网与局域网房间设置 `RoundContinueTimeoutTicks != 0`，权威端每局结束都会执行 `AskRoundContinue()` 并递增 `_decisionId`。`ReplayReconstructor.ReconstructToFile` 此前为避免等待续局，强行把 `RoundContinueTimeoutTicks` 覆写为 `0` 并跳过 `AskRoundContinue()`，导致从第 2 局起 `_decisionId` 与权威 `ActionAnswer` 序列全部错位，终态公开哈希校验必失败并删除临时文件，客户端只在日志中打印错误而无任何本地录像落盘。
2. **回放 ID 不一致**：服务端 `FileReplayStore.BeginRecording` 与客户端 `LanGame.TrySaveReconstructedReplay` 各自调用 `ReplayPaths.NewReplayId()` 随机生成 16 位十六进制 ID，导致即使本地成功落盘，服务器回放列表的 `TryFindCachedReplay(dir, item.Id)` 也无法命中本地文件，仍显示「下载并播放」。

## Decision

1. **保留原始 `RoundContinueTimeoutTicks`**：`ReplayReconstructor.ReconstructToFile` 直接使用传入的 `config` 创建重演权威会话。重演期内 `RecordedActionProxy` 在 `AskRoundContinue` 中首拍即返回 `CommandVerb.Pass`，零等待通过同时保持 `_decisionId` 与线上权威端严格一致。
2. **确定性派生 `replayId`（零协议改动）**：在 `ReplayPaths` 新增 `DeriveReplayId(ulong seed, string? roomCode)`，规范化 `roomCode`（去空白、提取 ASCII 字母数字并转小写）后对 `mjr-id:{seed:x16}:{normalized}` 计算 SHA-256，取前 8 字节输出 16 位小写十六进制（不泄露种子）。
3. **两端对齐并直开本地缓存**：
   - `FileReplayStore.BeginRecording` 改用 `ReplayPaths.DeriveReplayId(seed, roomCode)`；
   - `LanGame.TrySaveReconstructedReplay` 在未收到有效 `replayId` 时改用 `ReplayPaths.DeriveReplayId(seed, roomCode)`；
   - `PublicRoom.BuildReplayRow` 在 `TryFindCachedReplay` 命中本地文件时，点击「播放」直接打开本地路径。

## Alternatives considered

- **在 `Welcome` 或终局新增 `replayId` 协议字段**：需要升级 `ProtocolVersion` 与握手/同步帧结构，改动面更大；确定性派生在双方已持有 `(seed, roomCode)` 的前提下实现零协议改动。
- **在 `ReplayReconstructor` 中按序而非按 `DecisionId` 消费 `ActionAnswer`**：掩盖协议与逻辑对齐问题，弱化重演校验可靠性；保留原始配置并按 `DecisionId` 精确匹配更稳健。

## Consequences

- 公网与局域网对局（含开启续局确认的多局房间）终局后能在本地稳定重演出标准全景 v2 `.mjr`，且文件名 ID 与服务端列表一致。
- 「服务器回放」与公网大厅回放列表会自动把本地已保存的本人对局识别为「播放」并直接打开；仅查看他人对局或手动删除后补回时才需下载。
- `DeriveReplayId` 使用单向 SHA-256 截断，不会从文件名或 HTTP API 列表反推出对局随机种子。
