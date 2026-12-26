# Agent Note: 公网服务器自动删除不完整回放

Status: implemented — `FileReplayStore` 仅保留正常终局回放，中断关房及启动时发现的历史未完整记录均自动删除且不提供下载。

## Problem

联机房间中途解散或全真人离线时会产生 `completed=false` 的半截录像，既占用 30 局保留名额，也会在回放列表里暴露无法看完的残局文件。

## Decision

- `FileReplayStore.RegisterCompletedFile` 收到 `completed == false` 时直接删除对应 `.mjr` 文件并记录日志，不计算哈希、不写入 `manifest.json`。
- `FileReplayStore.LoadAndRepair` 启动读取 `manifest.json` 时跳过 `Completed == false` 的历史记录并标记清单脏位，紧接着的孤儿文件扫描会自动删除对应的磁盘 `.mjr` 并重写清单。
- `ISessionReplayHook` 与 `TcpSessionHost` 的录制生命周期保持不变，本地单机录制与回放格式 `.mjr` 不受影响。

## Alternatives considered

- **保留不完整回放但不在 HTTP 列表返回**：磁盘仍被残局占用，且保留上限名额仍会被消耗，故改为直接删盘。
- **开局先写内存缓冲、终局再一次性落盘**：长局期间内存占用较高，且对既有 `ReplayWriter` 流式写入改动较大，故改为沿用流式落盘并在中断收尾时删除。

## Consequences

- 公网服务器 `manifest.json` 与 `/replays` 列表只会出现正常终局的完整回放。
- 升级重启时，历史遗留的不完整回放条目及其磁盘文件会被自动清理。
- `ReplayOpenStatus` 语义不变；请求已丢弃的 id 返回 404。
