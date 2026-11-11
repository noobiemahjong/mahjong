# Agent Note: 回放金标夹具与 AOT 回放冒烟

Status: implemented — 金标以「录制终态哈希 == Trailer finalStateHash」唯一链取证，夹具由真实录制路径入库，AOT 冒烟加回放步。

## Problem

M1 的验收要回答两件事：录制出的回放终态与录制会话终态是否一致，以及导出后的独立 exe 能否打开并驱动回放。两者都需要一个**稳定的输入**与一条**可判定的断言链**：没有入库夹具，金标断言只能依赖运行时临时录制，测试无法复现；没有 AOT 侧标记，回放是否在导出产物里可用只能靠人工看窗口。整文件字节比较也不可行——同一 seed 重录仍会变。

## Decision

- 夹具 `src/Mahjong.Tests/fixtures/replay/20261031.mjr` 由**真实客户端录制路径**产出：`--autoplay --record`，固定 seed `Startup.AutoplaySeed`、tickRate `Startup.AutoplayTickRate`、局数 `Startup.AutoplayRoundCount`、四 Bot；产物改名 `<seed>.mjr` 按二进制入库，测试经 `AppContext.BaseDirectory` 读（csproj 的 `fixtures\replay\**\*.mjr` 复制条目）。
- 金标断言只有一条权威链：**夹具常量 == 夹具 Trailer `finalStateHash` == 同 seed 同脚本重录的 `StateHash.Compute`**，回放侧不跑 Flow、不重建 `GameState`、不重算终态哈希。断言比较解码后序列与哈希，**不比较整文件字节**：`createdAtUnixMs`、`GameEnded` 内嵌 `replayId`、Trailer `sha256Body` 每次录制都不同。
- AOT 冒烟在 GUI 步之后新增回放步：以 `--replay <夹具>` 起交互进程，等 `REPLAY READY frames=<n>`（恰一行、`<n>` 等于从夹具 Trailer 解析出的 `frameCount`）与 `REPLAY SEEK MS` 齐后结束进程，**不断言退出码**；stderr 沿用既有两行证书噪音白名单，出现 `ERROR:` 即失败。
- 性能取数：AOT exe 无法在进程内自动触发「0 → 第 8 局起点」的 seek，故 seek 两项与回放结构内存由 `Category=Benchmark` 用例（JIT）取 5 次中位并标注强度，AOT 侧只保留 `REPLAY SEEK MS` 单行作冷启动佐证，门槛不变（`CR-M1SPEC-10`）。

## Alternatives considered

- **等价 API 路径生成夹具**（`LocalSessionFactory.CreateFourBots` + `AttachRecorder` + `ReplayWriter`）：规格允许，但真实录制路径在 headless 下可达时优先它，避免夹具与产品录制路径分叉。
- **整文件字节重录一致**：`createdAtUnixMs` 取真实时钟、`replayId` 随机、`sha256Body` 随 Body 变化，字节级断言必假失败；只在需要证明「未改内容」时对夹具本体做 SHA-256。
- **给 `--replay` 加 seek 参数取 AOT 性能值**：要改 T-3 已交付入口与 D-M1-11 的「入口只有 `--replay <path>`」，代价大于收益；JIT 中位与 AOT 单行足以判门槛。
- **手工点击取拖动性能**：不可自动化、不可复跑，不产生可审计证据。

## Consequences

- 夹具为二进制入库（48.5KB），`.gitignore` 的 `replays/` 只匹配同名目录，夹具不被命中；`git check-ignore -v` 零命中由断言 6 守护。
- 断言 6 依赖 `git`：测试内以 `AppContext.BaseDirectory` 向上找含 `.git` 的仓库根，git 不可用时不静默跳过。
- 夹具大小不在 T-4 §1 正文「100–300KB」区间（`CR-M1SPEC-12`，表内判据 ≤300KB 满足）；`GameEnded` 的 `0x10` 是 replayIdLen 前缀（payload 偏移 20）而非首字节（`CR-M1SPEC-13`）。
- 换 seed 会改 `finalStateHash` 与 Index，须重出夹具并同步金标常量；现有夹具 8 局中 7 局流局，非零 `scoreDelta` 只有第 4 局。
