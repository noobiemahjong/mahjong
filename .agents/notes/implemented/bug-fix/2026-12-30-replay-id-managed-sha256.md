# Agent Note: ReplayPaths.DeriveReplayId 改用 ManagedSha256 修复安卓 NativeAOT 终局闪退

Status: implemented — `ReplayPaths.DeriveReplayId` 移除 `System.Security.Cryptography.SHA256` 改用纯托管 `ManagedSha256`，并新增架构守卫防止回归

## Problem

局域网或公网联机在 Android `linux-bionic-arm64` NativeAOT 包上打到最后一局时，出现自摸特效后两台设备同时闪退且未进入结算界面。最后一局结束跳过 `AskRoundContinue()`，会话在播放自摸特效的同一 `Step` 内立刻消费 `SyncValue(SyncTag.ReplaySeed)` 并触发 `OnGameEnded` → `LanGame.TrySaveReconstructedReplay` → `ReplayPaths.DeriveReplayId` → `SHA256.HashData`。Android `linux-bionic` 运行时不带 OpenSSL 与 Android JNI 加密桥，调用 BCL `SHA256.HashData` 直接触发 `SIGABRT`（`libc.so abort`）。

## Decision

1. 将 `src/Mahjong.Session/Replay/ReplayPaths.cs` 的 `DeriveReplayId` 改为调用 `ManagedSha256.HashData(input)` 并移除 `using System.Security.Cryptography;`，保持输出与原 `SHA256.HashData` 前 8 字节完全一致。
2. 在 `ReplayPathsTests` 增加 `DeriveReplayId_MatchesSystemSha256Prefix` 对拍测试，锁定与既有服务端/客户端派生回放 ID 的逐字节兼容性。
3. 新增 `src/Mahjong.Tests/Architecture/AndroidAotCryptoGuardTests.cs`，扫描 `Mahjong.Core`、`Mahjong.Session`、`Mahjong.Client`（排除 `bin`/`obj`/`.godot`/`android`），去注释后拦截 `SHA1`/`SHA256`/`SHA384`/`SHA512`/`MD5`/`IncrementalHash`/`HMACSHA*`/`RandomNumberGenerator`（仅放行 Windows 分支门控的 `EntropySource.cs` 使用 `RandomNumberGenerator`）。

## Alternatives considered

- **在 `SessionAssemblyDependencyTests.ForbiddenSourceTokens` 中追加加密 token**：该测试仅覆盖 `Mahjong.Session` 不覆盖 `Mahjong.Core` 与 `Mahjong.Client`，且其内部 `SourceScanner_ExemptsTimeProviderOnlyUnderNetwork` 断言依赖既有表长关系；独立的 `AndroidAotCryptoGuardTests` 覆盖三个客户端可达工程且支持词边界正则避免误报 `ManagedSha256`。
- **仅在 Android 端跳过 `TrySaveReconstructedReplay`**：会让安卓玩家丢失联机终局回放，且无法修复 `ReplayPaths.DeriveReplayId` 本身对 OpenSSL 的隐式依赖。

## Consequences

- Android NativeAOT 终局重演与服务端 `FileReplayStore` 计算出的 `replayId` 与原 `SHA256` 前 8 字节逐字节一致，不再触发 `SIGABRT`。
- 后续在 `Core`、`Session`、`Client` 任意位置误引入依赖 OpenSSL 的 BCL 加密 API 会被 `AndroidAotCryptoGuardTests` 在单测阶段直接拦截。
