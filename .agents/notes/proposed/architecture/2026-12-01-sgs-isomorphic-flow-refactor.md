# Agent Note: 统一同构镜像基线（D25）——非阻塞协程、零 Ask 与服务端隐式自动 Pass

Status: proposed — 拟按 M2.6 分八个子任务（T-1..T-7，含 T-3a/T-3b）重构，将单机、服务端、局域网客机、观战与回放统一到同一套 GameSession 流程，取代 EventViewCore 与 RequestOpened，并同批统一 DESIGN.md 基线。

## Problem

既有基线 [docs/DESIGN.md](../../../../docs/DESIGN.md) 自身存在内部矛盾：§3.1、§6.3 末尾与 §7.1 要求参考 `E:\learn\sgs` 跑同构 Flow 且「没有 Ask 包」，而 §5.2、§5.3、§6.3、§10.2 与附录 C 又定义了 `RequestOpen` / `RequestClosed` 与 15 种状态事件。此前的 [2026-10-28-local-view-vs-mirror.md](../../implemented/architecture/2026-10-28-local-view-vs-mirror.md) 与 [2026-11-15-m2t2c-client-mirror-and-input.md](../../implemented/architecture/2026-11-15-m2t2c-client-mirror-and-input.md) 顺着 Ask 与事件流落地，演变成双份状态机，既违背本项目的学习与同构目标，也让后续 M2.5 动效与规则扩展持续承担双端维护成本。

## Decision

在 [docs/DESIGN.md](../../../../docs/DESIGN.md) 新增决策 **D25** 并彻底统一 §5.2/§5.3/§5.4/§6.3/§6.4/§10.2 与附录 C，按 [M2.6 同构架构重构](../../../../docs/milestones/M2.6-同构架构重构.md) 分阶段落实以下设计：

1. **保留 `ActionScheduler` 非阻塞协程 + 服务端 tick 计时器**：SGS 的阻塞等待依赖 `Semaphore.WaitOne(timeout)` 与 `Thread.Abort`（.NET 10 已移除且不利于 Godot/AOT）；本仓改用单线程 `yield return ActionState.WaitUntil(...)` 协程，超时判定完全由服务端逻辑 tick 计时器驱动。
2. **独立未知牌种哨兵与幂等就地揭示**：定义 `TileType.Unknown`（`Id = 0xFFFF`）与 `Tile.Unknown => new(UnknownId, TileType.Unknown)`，从根源避免 `default(TileType).Id == 0` 撞合法 1 万；`TileZone` 放行多张未知牌，`Remove(Tile)`/`IndexOf(Tile)` 对未知牌抛 `ArgumentException`，`RevealAt` 对同 ID 幂等；本座手牌出现未知牌直接断言 Desync。
3. **成对 `ISyncChannel` API、显式补杠槽位与每流独立连续 `Seq`**：将渠道接口统一为成对签名（`TrySyncValue`/`TrySyncReveal`/`TrySyncAnswer`），权威发布返回真值、镜像消费返回本地可见值，模式分支沉入通道层；补杠通过 `ActionAnswer.Slot` 显式传槽位给 `KongSkill`，杜绝非本座镜像选错副露；6 条视角流各自维护连续 `Seq`（1, 2, 3...），彻底消除“跳号猜过滤”。
4. **恒开窗 + 服务端隐式自动 Pass + 双端候选集对拍**：自己回合合并为单一 `AskTurnAction`；弃牌与抢杠响应窗口在流程上恒开窗，权威端对无合法动作座位同拍内部置 `Pass`（无人可响应时 0 额外 RTT 直出 `ActionAnswer(Pass)`），无合法动作客户端不弹 UI 也不发 `Pass`；T-3b 在每个响应点对拍「权威候选集 == 各镜像本地合法集」以封死双端校验器分歧风险。
5. **明确权威/镜像三处不对称与表现层时钟边界**：仅 RNG、超时自动决策与响应仲裁归权威端；Mirror 强制 `IRandomSource == null` 且绝不本地触发超时。UI 倒计时使用 `批头 AuthorityTick + 本地单调时钟增量`，逻辑层禁读。
6. **不发整墙牌序与任务顺序优化**：牌墙不下发未摸牌序，回放 Trailer 存 `StateHash.ComputePublicView(255)`；任务按 `T-3a → T-3b → T-4（单机 + 同构回放）→ T-5（协议 + 宿主 + 同批迁移 25 个宿主测试）→ T-6（局域网客机）→ T-7（收口）` 推进，保证每个任务结束 L1 全绿。

## Alternatives considered

- **维持现有事件 apply 架构**：省去重构成本，但保留 `EventViewCore` 双份状态机与 `RequestOpened`，违背同构目标。
- **条件开窗（广播 `HasResponseWindow`）**：免去无效等待，但显式泄露“有人持有对子/可抢杠”且增加条件同步分支。
- **定向私有窗口提示 `YouMayRespond(decisionId)`（仅发给候选座位）**：零显式泄漏、零多余 RTT，但实质仍是私有 Ask 包且引入第五类原语；本项目在确定性共享 `CardAndSkillVerifier` + T-3b 双端候选集对拍兜底下，恒开窗隐式自动 Pass 更纯粹。
- **在 255 流发牌时额外揭示整条 136 张牌墙以复算 `StateHash.Compute`**：为未摸牌墙硬编码额外流程，改由 Trailer 存 `ComputePublicView(255)` 更自然。
- **用 `LegacyEventBridge` 反向合成旧事件实现单类过渡**：M2.6 期间旧 `GameSession` 冻结不动，不存在双份并行演进漂移；冻结旧类 + T-3a 薄适配既有测试更简洁。

## Consequences

- **版本三元组递增**：`ProtocolVersion`、`RulesVersion` 与 `.mjr` 版本号在 T-4/T-5 同步递增，旧客户端与旧录像由版本门控明确拒绝。
- **T-5 至 T-6 过渡窗**：T-5 切换 `TcpSessionHost` 至新协议并同批迁移 25 个宿主/重连/观战测试后，至 T-6 完成 `LanGame` 接入前，GUI 局域网客机暂不可玩（显式接受项，T-6 立即恢复）。
- **时序侧信道边界**：服务端隐式自动 Pass 消除了协议显式泄漏，但真有人可碰并思考后再点过仍会产生客观停顿（与商业麻将一致），属于已接受的物理边界。
- **排期与收口**：M2.5 T-5..T-7 与 M3 阻塞至 M2.6 收口；T-7 仅对 `docs/DESIGN.md` 做终检，将本 Note 迁至 `implemented/architecture/`，为旧架构 Note 补交叉链接，并刷新 `architecture.md`、`subsystems/` 与 `specs/`。
