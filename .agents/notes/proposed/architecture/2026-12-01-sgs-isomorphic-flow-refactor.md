# Agent Note: 统一同构镜像基线（D25）——非阻塞协程、零 Ask 与服务端隐式自动 Pass

Status: proposed — 拟按 M2.6 分八个子任务（T-1..T-7，含 T-3a/T-3b）重构，将单机、服务端、局域网客机、观战与回放统一到同一套 GameSession 流程，取代 EventViewCore 与 RequestOpened，并同步修正 DESIGN.md 基线。

## Problem

既有基线 [docs/DESIGN.md](../../../../docs/DESIGN.md) 自身存在内部矛盾：§3.1、§6.3 末尾与 §7.1 要求参考 `E:\learn\sgs` 跑同构 Flow 且「没有 Ask 包」，而 §5.3 与 §6.3 包清单又定义了 `RequestOpen` / `RequestClosed`。此前的 [2026-10-28-local-view-vs-mirror.md](../../implemented/architecture/2026-10-28-local-view-vs-mirror.md) 与 [2026-11-15-m2t2c-client-mirror-and-input.md](../../implemented/architecture/2026-11-15-m2t2c-client-mirror-and-input.md) 顺着 Ask 与事件流那一半落地，演变成「服务端下发 15 种结果事件 + `RequestOpened`，客户端用 `EventViewCore` / `LiveView` 记账，回放用 `ReplayView` 记账」的双份状态机。这既不符合本项目的学习与同构目标，也让后续 M2.5 动效与规则扩展持续承担双端维护成本。

## Decision

新增 [docs/DESIGN.md](../../../../docs/DESIGN.md) 决策 **D25** 并消除 §5.3/§6.3 矛盾，按 [M2.6 同构架构重构](../../../../docs/milestones/M2.6-同构架构重构.md) 分阶段落实以下架构：

1. **保留 `ActionScheduler` 非阻塞协程取代 SGS 阻塞线程**：不引入 `Thread.Sleep`/`Semaphore`/`Thread.Abort`（.NET 10 已移除且不适配移动端/AOT），继续用单线程 `yield return ActionState.WaitUntil(...)` 推进同构 `GameSession`。
2. **未知牌占位 + 幂等就地揭示**：`TileZone` 放行多张 `Tile.Unknown`（`Id = 0`），`Remove(Tile)` 与 `IndexOf(Tile)` 对未知牌直接抛 `ArgumentException`（强制按槽位 `RemoveAt`）；`RevealAt(slot, tile)` 对同 `tile.Id` 幂等放行、对不同真牌抛错；`GameState` 新增 `DealUnknown(bankerSeat)`。
3. **单一事实载体与闭集同步原语**：线上与回放流收敛为四类原语——`SyncValue`（闭集 `SyncTag`，首版仅 `Banker`）、`CardReveal`（牌面身份唯一载体，先于对应决策执行发布）、`ActionAnswer`（仅含 `decisionId, seat, verb, slot, authorityTick`，不重复携带 `tileId`）、`SeatControl`（座位托管状态与 `UiDetached`/`UiAttached`）。
4. **恒开窗 + 服务端隐式自动 Pass**：自己回合合并为单一 `AskTurnAction(seat)`；弃牌与抢杠响应窗口在流程和流结构上**恒开窗**（无 `HasResponseWindow` 广播，协议层零显式泄漏），但服务端在进入响应点同拍即用 `CardAndSkillVerifier` 对无合法响应的座位内部记为 `Pass`（无人可响应时 0 额外 RTT 当拍直出 `ActionAnswer(Pass)`），无合法动作的客户端不弹 UI 也不上发 `Pass`，兼顾同构干净度与公网低延迟。
5. **明确权威/镜像唯一允许的三处不对称**：仅 RNG 消费、超时自动决策与响应窗口仲裁在 `if (IsAuthority)` 内执行；Mirror 模式强制 `IRandomSource == null`、不按本地时钟触发超时、只由同步批内 tick 驱动。`IPlayerProxy` 按每座一个独立实例装配。
6. **不发整墙牌序，回放 Trailer 存 `ComputePublicView(255)`**：牌墙仅在摸牌/翻马时按正常流程揭示，不向 255 流硬编码 136 张整墙揭示；`StateHash.ComputePublicView(state, viewerSeat)` 对非本座手牌仅编码 `Hand.Count`，保证权威、客机与回放逐决策点可对账。
7. **顺序优化与既有测试复用**：T-3 拆分为 T-3a（权威核心 + 薄适配器复用既有规则回归测试）与 T-3b（镜像模式 + 七端内存对拍、`DecisionTrace` 与 200 种子随机对拍）；先做无网络的同构回放（T-5）验证镜像与追帧，再做局域网客机（T-6）直接复用追帧逻辑；T-7 清理旧流、对齐文档与 AOT 收口。

## Alternatives considered

- **维持现有事件 apply 架构**：省去重构工作量，但保留 `EventViewCore` 双份状态机与 `RequestOpened`，违背同构镜像目标。
- **纯 SGS 恒开窗（服务端等待三家客户端上发 `Pass`）**：协议无显式泄漏，但公网下每张普通弃牌均多 1 个 `max(RTT)` 延迟，且无关座位的弱网/断线宽限期会拖慢全场每一张牌。
- **广播 `HasResponseWindow` 条件开窗**：虽免去多余等待，但向全员显式泄露“有人持有对子/可抢杠”且增加一个分支同步点。
- **在 255 流发牌时额外揭示整条 136 张牌墙以复算 `StateHash.Compute`**：为了校验未摸牌墙硬编码额外流程，破坏“牌墙仅在摸牌/翻马时揭示”的自然语义；改由 Trailer 存 `ComputePublicView(255)` 更干净。
- **用 `LegacyEventBridge` 反向合成旧事件实现单类过渡**：M2.6 期间旧 `GameSession` 冻结不变，不会发生双份逻辑并行演进漂移；专门编写再删除几百行反向桥接得不偿失，冻结旧类 + 拆分 T-3a/T-3b 更简洁。

## Consequences

- **版本三元组递增**：流程语义与协议帧均变化，`ProtocolVersion`、`RulesVersion` 与 `.mjr` 文件格式版本同步递增，旧客户端与旧录像由版本门控明确拒绝。
- **基线同步修正**：本提案已同批在 [docs/DESIGN.md](../../../../docs/DESIGN.md) 登记 D25 并修正 §5.3/§6.3，避免 T-7 收口时基线与实现冲突。
- **时序侧信道边界**：服务端隐式自动 Pass 消除了协议显式泄漏，但真有人可碰并思考后再点过仍会产生客观停顿（与商业麻将一致），属于已接受的物理边界。
- **排期与收口**：M2.5 T-5..T-7 与 M3 阻塞至 M2.6 收口；T-7 收口时将本 Note 迁至 `implemented/architecture/`，为旧架构 Note 补交叉链接，并刷新 `architecture.md`、`subsystems/` 与 `specs/`。
