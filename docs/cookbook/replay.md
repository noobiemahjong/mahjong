# cookbook：录制与回放播放

本页给出录制、播放与金标复现的可复制命令、期望输出与退出码；命令在仓库根执行，路径相对仓库根。格式契约见 [replay-format](../specs/replay-format.md)，类型与契约见 [replay](../subsystems/replay.md)，全链验收口径见 [T-4 §2](../milestones/M1/T-4-金标与收口.md#2-全链验收)。

## 0. 前置

| 项 | 要求 |
|---|---|
| 客户端 | `build/windows/Mahjong.exe` 由 [aot-export](aot-export.md) 的导出步产出 |
| 夹具 | `src/Mahjong.Tests/fixtures/replay/20261031.mjr`，随测试工程复制到输出目录 |
| 录制目录 | `--record` 必须带目录实参（缺值以 1 退出），相对路径按进程工作目录解析、目录不存在时自动创建；环境变量 `MAHJONG_REPLAY_DIR` 强制覆盖 |

## 1. 录制 8 局

```powershell
build/windows/Mahjong.exe --autoplay --record build/replays
```

期望：stdout 出现 `AUTOPLAY READY`，末行 `GAME OK rounds=8`；`build/replays` 下新增一个 `{yyyyMMdd-HHmmss}-local-{replayId}.mjr`（`replayId` 为 16 位小写 hex）。退出码 0。

直落夹具目录：`build/windows/Mahjong.exe --autoplay --record src/Mahjong.Tests/fixtures/replay`，产物按 `20261031.mjr` 改名入库。

失败处置：目录不可写或打开失败时打印 `RECORD FAILED: <类型>: <消息>`、不装配录制器，对局照常跑完并打印 `GAME OK rounds=8`、退出 0；只有 `--record` 缺取值、与 `--replay`/`--smoke` 同给时才打印原因并以 1 退出。

## 2. 播放

```powershell
build/windows/Mahjong.exe --replay src/Mahjong.Tests/fixtures/replay/20261031.mjr
```

期望：启动时 `_Ready` 先静默重放一次，`REPLAY SEEK MS` 行出现在 `REPLAY READY` 之前；`REPLAY READY frames=<n>` 恰一行，`<n>` 等于 Trailer `frameCount`；每次拖动或选局打印一行 `REPLAY SEEK MS from=<帧> to=<帧> value=<毫秒>`。退出码 0（点 `退出` 或关闭窗口）。

`--replay` 是交互模式，要等窗口关闭才退出：脚本侧只等标记齐再结束进程，不断言退出码；内容加载失败打印 `回放内容加载失败` 并退出 1。

失败处置：拒播打印 `REPLAY REJECTED kind=<分类> message=<明细>` 并置灰、只留 `退出`——版本类改录制侧版本常量，`ContentHash` 比对 `content/manifest.json`，`Format`/`Unreadable` 回第 1 步重录；`flags.bit0 = 0` 的副本打印 `REPLAY INCOMPLETE`，只播到最后一个完整局。

## 3. 金标复现

```powershell
dotnet build Mahjong.sln -warnaserror
dotnet test Mahjong.sln --no-build --filter "FullyQualifiedName~Session.Replay.ReplayGolden"
```

期望：构建末段 `0 个警告`/`0 个错误`；测试末行 `失败:     0，通过: <N>，已跳过:     0，总计: <N>`，六个 `ReplayGolden*` 类各一条断言通过。两条命令退出码均 0。

整组回放用例（含逐字节解析 Trailer 的断言）用 `--filter "FullyQualifiedName~Session.Replay"` 跑。

失败处置：断言 1 比较夹具常量、Trailer 32 字节与同 seed 重录由 `StateHash.Compute` 现算的终态，三者任一不等先查 seed、内容摘要与录制器是否失败收尾；断言 3 比较两次独立播放的帧三元组（帧号、种类、payload 字节），不涉及 `StateHash.Compute`；两者都不比整文件字节，逐字节差异先查 `createdAtUnixMs`/`replayId`/`sha256Body` 三个每场不同的字段；断言 6 依赖 `git` 可用，失败先确认仓库根与 `git check-ignore` 退出 1。

## 4. 一次跑完

```powershell
build/windows/Mahjong.exe --autoplay --record build/replays && build/windows/Mahjong.exe --replay src/Mahjong.Tests/fixtures/replay/20261031.mjr && dotnet test Mahjong.sln --filter "FullyQualifiedName~Session.Replay"
```

期望：三段输出分别如上，整体退出码 0；第一段产物落在 `build/replays`，第二段播夹具（文件名固定），点 `退出` 后才继续。

AOT 冒烟中的回放步与标记见 [aot-smoke README](../../tools/aot-smoke/README.md#assertions)；构建与门禁见 [build](build.md)。
