# T-3b：镜像模式、七端内存对拍、`DecisionTrace` 与 200 种子随机验证

状态：见任务表
依赖：[T-3a](T-3a-同构权威流程与测试适配.md)
对应 master：[M2.6](../M2.6-同构架构重构.md)
验收：L1（`dotnet build Mahjong.sln -warnaserror`、`dotnet test Mahjong.sln` 0 失败）；C1–C8 全过。

## 1. 目标

在 `IsomorphicGameSession` 上补齐 `Mirror`（镜像）运行模式，明确并固化权威与镜像间唯一允许的三处不对称边界，并通过「1 权威 + 4 座镜像 + 1 身份盲观战 + 1 全景镜像」的 200 种子随机对拍、`DecisionTrace` 轨迹比对与重连追帧验证，彻底杜绝隐性 Desync。

## 2. 权威 / 镜像唯一允许的三处不对称（硬约束）

除以下三处纯权威产出分支外，权威端与镜像端跑过完全相同的协程代码与 `GameState` 状态转移：

| 允许不对称点 | Authority 模式 | Mirror 模式（硬约束） |
|---|---|---|
| 1. 随机源（RNG） | 持有 `IRandomSource`，执行首局起庄与 `Deal(rng, banker)`，写 `SyncValue` / `CardReveal` | `_rng` 强制为 `null`（传非 null 构造抛异常）；任何 RNG 访问断言失败；调用 `DealUnknown(banker)` 并消费同步原语 |
| 2. 超时与逻辑时钟 | 由宿主按 10Hz 推进 `Step(tick)`，到 `deadlineTick` 由权威产出确定性自动出牌/过并写 `ActionAnswer` | **绝不按本地时钟或 `Step` 次数触发超时**；`Step` 仅推进协程消化已到 `SyncRecord`，逻辑时钟只取同步记录自带的 `AuthorityTick` |
| 3. 响应窗口仲裁与托管切换 | 收集多座提交、隐式自动 Pass 无候选座、执行仲裁与 `ScanGraceDeadlines`，产出 `ActionAnswer` / `SeatControl` | 仅消费权威广播的 `ActionAnswer` 与 `SeatControl`；本座有合法动作时通过 `LocalUiPlayerProxy` 上报，无合法动作不弹 UI 也不发 `Pass` |

- 所有不对称判断统一收口在 `if (_channel.IsAuthority)` 辅助方法中，不在业务结算、出牌、副露、计分、翻马代码内散落模式分支。

## 3. 镜像消费与对拍取样口径

- **成对消费**：发牌消费本视角可见的 `CardReveal`（他座无帧、维持未知占位）；摸牌消费本视角可见的 `CardReveal`；进入 `AskTurnAction` 或并发响应点后，非阻塞等待 `TryConsumeAnswer(decisionId, out answer)`；消费到非 `Pass` 答案后，先消费该动作配对的公开 `CardReveal`（`RevealAt` 同 ID 幂等），再执行同一份 `Discard` / `Skill.Commit` / `ScoreManager`。
- **对拍取样点**：固定在一个 **`decisionId` 对应的 `ActionAnswer` 及配对 `CardReveal` 全部消费并完成状态转移之后**（不中途取样），保证两端恰好处于同一逻辑节点。
- **`DecisionTrace` 轨迹比对**：权威端与每个镜像端各记录轻量调试轨迹 `(decisionId, kind, verb, seat, roundNo)`；对拍时不仅校验公开视图哈希，还逐条比对轨迹完全一致，防止“分支路径漂移但巧合落到同一状态”。
- **终局全景校验**：全景镜像（255）在终局时以 `StateHash.ComputePublicView(mirror.State, 255)` 与权威端 `StateHash.ComputePublicView(auth.State, 255)` 逐字节比对一致（不校验未摸牌墙序）。

## 4. 七端内存对拍与 200 种子随机测试

在 `src/Mahjong.Tests/Session/Isomorphic/` 构建无网络、纯内存七端对拍套件：
1. **定向变体全覆盖对拍**：1 权威 + 4 座镜像 + 1 身份盲观战 + 1 全景镜像，覆盖普通自摸、七对、无鬼、碰/明杠/暗杠/补杠、抢杠胡、杠上开花承包、12 张承包、跟庄、连庄、中马、流局与超时自动出牌。
2. **200 种子随机确定性对拍**：用 200 个连续确定性种子跑满 4 Bot 8 局（总计 1,600 局），每个 `decisionId` 闭环后断言 6 个镜像视角与权威端的 `ComputePublicView` 哈希和 `DecisionTrace` 100% 一致。
3. **中途重连与观战追帧对拍**：在第 3、5、7 局随机决策点销毁某座镜像与观战镜像，新建空镜像挂 `UiDetached = true` 从 `seq = 1` 追帧至当前 `LastSeq` 再 `UiAttached`，断言其状态、公开哈希、未决 `DecisionId` 与持续在线镜像完全一致，且追帧期间未误触发任何本地超时或表现回调。

## 5. 判据 C1–C8

| 编号 | 判据 |
|---|---|
| C1 | Mirror 模式强制 `IRandomSource == null`，且单帧高速追帧 500 步绝不误触发本地超时自动出牌 |
| C2 | 权威与镜像的唯一三处不对称完全收口在 `if (_channel.IsAuthority)` 辅助边界内 |
| C3 | 定向全变体七端对拍（含抢杠/承包/中马/七对/流局/超时）每决策点 `ComputePublicView` 与 `DecisionTrace` 100% 一致 |
| C4 | 200 种子（1,600 局）七端随机对拍零 Desync、零 `SyncStreamMismatchException` |
| C5 | 终局全景镜像与权威端 `StateHash.ComputePublicView(state, 255)` 逐字节一致 |
| C6 | 任意中途断线重连与局中观战从 `seq = 1` 追帧后，状态与持续在线镜像完全一致，追帧期 `IPresentationSink` 零误触 |
| C7 | 向镜像流注入错序/缺帧同步记录时，立刻抛出 `SyncStreamMismatchException` 并停止推进 |
| C8 | 4 Bot 同构权威 + 全景镜像跑满 8 局耗时满足既有性能基线（单场重放 < 200ms） |

## 6. 涉及文件与测试

- 修改：`src/Mahjong.Session/IsomorphicGameSession.cs`、`IsomorphicGameSession.Flow.cs`、`IsomorphicGameSession.Seats.cs`、`IsomorphicSessionFactory.cs`。
- 新增测试（`src/Mahjong.Tests/Session/Isomorphic/`）：`SevenWayVariantsParityTests.cs`、`TwoHundredSeedParityTests.cs`、`MirrorReconnectCatchupTests.cs`、`MirrorMismatchDetectionTests.cs`。
