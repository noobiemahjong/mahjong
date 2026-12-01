# T-3b：镜像模式、七端内存对拍、候选集对拍与随机种子验证

状态：见任务表
依赖：[T-3a](T-3a-同构权威流程与测试适配.md)
对应 master：[M2.6](../M2.6-同构架构重构.md)
验收：L1（`dotnet build Mahjong.sln -warnaserror`、`dotnet test Mahjong.sln` 0 失败）；C1–C8 全过。

## 1. 目标

在 `IsomorphicGameSession` 上补齐 `Mirror`（镜像）运行模式，固化权威与镜像唯一允许的三处不对称边界，并通过「1 权威 + 4 座镜像 + 1 身份盲观战 + 1 全景镜像」的定向全变体对拍、响应点双端候选集对拍、可选注入 `DecisionTrace` 比对以及随机种子对拍，确保零隐性 Desync。

## 2. 权威 / 镜像唯一允许的三处不对称（硬约束）

得益于 T-2 的成对 `ISyncChannel` API，常规揭示与答案消费在 `RunGameLoop` 中字面一致；仅以下三处纯权威产出逻辑收口在 `if (_channel.IsAuthority)` 辅助边界内：

| 允许不对称点 | Authority 模式 | Mirror 模式（硬约束） |
|---|---|---|
| 1. 随机源（RNG） | 持有 `IRandomSource`，执行起庄与 `Deal(rng, banker)` | `_rng` 强制为 `null`（传非 null 构造抛 `ArgumentException`）；调用 `DealUnknown(banker)` |
| 2. 超时与逻辑时钟 | 由宿主按 10Hz 推进 `Step(tick)`，服务端 tick 计时器到 `deadlineTick` 产出确定性自动出牌/过 | **绝不按本地时钟或 `Step` 次数触发超时**；`Step` 仅消化已到 `SyncRecord`，逻辑时钟取同步记录自带的 `AuthorityTick` |
| 3. 响应窗口仲裁与托管切换 | 扫候选隐式自动 Pass、执行仲裁与 `ScanGraceDeadlines` | 仅消费权威广播的 `ActionAnswer` 与 `SeatControl`；无合法响应不弹 UI 也不发 `Pass` |

## 3. 对拍取样、候选集校验与零分配 `DecisionTrace`

- **对拍取样点**：固定在每个 `decisionId` 对应的 `ActionAnswer` 及配对 `CardReveal` 全部消费并完成状态转移之后（不中途取样）。
- **响应点双端候选集对拍**：每次进入弃牌/抢杠响应点时，对拍夹具断言「权威端判定的合法候选座位集合 == 四个座位镜像各自本地 `CardAndSkillVerifier` 判定的可响应集合」，彻底封死“隐式自动 Pass 因双端校验器分歧导致干等超时”的风险。
- **可选注入 `IDecisionTraceRecorder`**：仅在测试或调试构造时注入（默认 `null`，生产路径零堆分配），记录 `(decisionId, kind, verb, seat, roundNo)` 供逐条轨迹比对。
- **终局全景校验**：全景镜像（255）终局以 `StateHash.ComputePublicView(mirror.State, 255)` 与权威端 `StateHash.ComputePublicView(auth.State, 255)` 逐字节比对一致。

## 4. 七端内存对拍与分层随机测试

在 `src/Mahjong.Tests/Session/Isomorphic/` 构建无网络、纯内存七端对拍套件（1 权威 + 4 座镜像 + 1 身份盲观战 + 1 全景镜像）：
1. **定向变体全覆盖对拍**：覆盖普通自摸、七对、无鬼、碰/明杠/暗杠/补杠（含双碰可补杠显式槽位场景）、抢杠胡、两类承包、跟庄、连庄、中马、流局与超时自动出牌。
2. **分层随机对拍**：
   - **默认 `dotnet test` 冒烟**：20 个确定性种子（160 局）七端全对拍，保证日常 L1 耗时秒级；
   - **长测套件（`[Trait("Category", "LongRunning")]`）**：200 个确定性种子（1,600 局）七端全对拍，按需或收口执行。
3. **中途重连与观战追帧对拍**：在第 3、5、7 局随机决策点重建空镜像挂 `UiDetached = true` 从 `seq = 1` 追帧至当前 `LastSeq` 再 `UiAttached`，断言状态、公开哈希、未决 `DecisionId` 与持续在线镜像一致，追帧期零本地超时、零表现回调。

## 5. 判据 C1–C8

| 编号 | 判据 |
|---|---|
| C1 | Mirror 模式强制 `IRandomSource == null`，且单帧高速追帧 500 步绝不误触发本地超时 |
| C2 | 权威与镜像的唯一三处不对称完全收口在 `if (_channel.IsAuthority)` 辅助边界内 |
| C3 | 定向全变体七端对拍（含双碰补杠、抢杠、承包、中马、七对、流局、超时）每决策点 `ComputePublicView` 与 `DecisionTrace` 100% 一致 |
| C4 | 每个响应点断言「权威候选座位集 == 各镜像本地合法判定集」全部成立 |
| C5 | 20 种子默认冒烟与 200 种子 `LongRunning` 七端随机对拍零 Desync、零 `SyncStreamMismatchException` |
| C6 | 终局全景镜像与权威端 `StateHash.ComputePublicView(state, 255)` 逐字节一致 |
| C7 | 任意中途断线重连与局中观战从 `seq = 1` 追帧后状态一致，追帧期 `IPresentationSink` 零误触 |
| C8 | 错序/缺帧同步记录立即抛 `SyncStreamMismatchException`；生产默认 `IDecisionTraceRecorder == null` 零分配 |

## 6. 涉及文件与测试

- 修改：`src/Mahjong.Session/IsomorphicGameSession.cs`、`IsomorphicGameSession.Flow.cs`、`IsomorphicGameSession.Seats.cs`、`IsomorphicSessionFactory.cs`、`Sync/IDecisionTraceRecorder.cs`。
- 新增测试（`src/Mahjong.Tests/Session/Isomorphic/`）：`SevenWayVariantsParityTests.cs`、`RandomSeedParityTests.cs`（20 种子默认 + 200 种子 `LongRunning`）、`MirrorReconnectCatchupTests.cs`、`MirrorMismatchDetectionTests.cs`。
