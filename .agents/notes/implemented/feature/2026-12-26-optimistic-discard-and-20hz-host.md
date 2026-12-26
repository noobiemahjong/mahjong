# Agent Note: 表现层乐观出牌与联机宿主 20Hz

Status: implemented — 已在客户端表现层接入乐观出牌、四家飞牌动画与即时按键反馈，并把公网/局域网联机宿主默认逻辑频率提至 20Hz。

## Problem

公网服务经 Cloudflare Tunnel 代理，客户端点出牌后需等待往返 RTT、服务端 10Hz 等拍（平均 50ms、上限 100ms）及回包后的 `DiscardPauseSeconds`（0.55s），操作反馈明显拖沓；同时碰/杠/胡/过上发瞬间缺少即时听觉反馈。

## Decision

- 仅在 `Mahjong.Client` 表现层做乐观出牌：`LanUiPlayerProxy.TrySubmitAction` 已用同口径 `ICardAndSkillVerifier` 预校验，轮到本座 `TurnAction` 出牌上发瞬间记录 `_pendingDiscard`、立即播放出牌音效/语音，并由 `TableViewProjection`（可选参数 `optimisticDiscardTileId`）临时隐藏该手牌、追加至己方牌河末尾。
- 权威 `OnDiscarded` 命中时清空 `_pendingDiscard`、跳过重复播音效与飞牌动画，并把出牌停顿扣减为 `max(0.12s, 0.55s - elapsed)`；未命中（如超时被代打）、换局、断线、失步或进入追帧时静默清除 `_pendingDiscard`，逻辑状态 `GameSession.State` 始终未被预测修改，下一帧自动回归权威局面。
- `Table.cs` 在 `Apply` 中比较前后 `TableViewState` 检测新增弃牌，为单机、联机、观战、回放四家统一播放 150ms 飞入牌河 ghost 动画；`AnimationsSuppressed`（追帧/快进）或发牌期跳过，所有节点回调校验 `IsInstanceValid`。
- 碰/杠/胡/过这类需要并发仲裁的动作不做乐观落桌，但在上发瞬间播放轻按音效（复用选牌音效）并隐藏操作按钮。
- 联机宿主（`RoomManagerOptions`、`Mahjong.Server/Program.cs`、`LanHostMode`）默认 `TickRate` 从 10Hz 提至 20Hz，并等比 ×2 保持现实秒数不变（`TurnTimeoutTicks=1200`、`ResponseTimeoutTicks=300`、`RoundContinueTimeoutTicks=500`、`GraceTicks=600`），同步在 `RoomManager.Create` 显式透传 `GraceTicks`；单机 `LocalGame`、`SessionConfig` 默认值与既有 10Hz 回放金标测试保持不变，协议与回放版本号不变。

## Alternatives considered

- **把乐观预测做进 `GameSession.State` 并支持回滚**：麻将是回合制且单写者出牌，预测进逻辑层会破坏同构同步、`StateHash` 校验与回放一致性，引入高昂回滚复杂度，故否决。
- **碰/杠/胡也做乐观落桌**：响应窗口存在他座更高优先级（如胡压碰、抢杠），乐观落桌后回退会制造严重错觉，故改为仅播轻按音效并隐藏按钮。
- **修改全局 `SessionConfig` 默认值或仅改公网服务器**：改全局默认值会影响既有 10Hz 回放金标夹具与单机节奏；仅改公网会导致局域网房主与公网体验不一致，故仅统一提升联机宿主默认值。
- **完全取消回包后的 `DiscardPauseSeconds`**：高延迟下回包后若立即进入下一家动作会显得突兀贴脸，故保留 0.12s 下限。

## Consequences

- 联机自己出牌从点击到离手与播音延迟降至 0ms，飞牌动画自然覆盖部分 RTT；碰/杠/胡/过具有即时听觉确认。
- 公网与局域网宿主服务端等拍延迟均值从 50ms 降至 25ms，且不递增 `ProtocolVersion` 与 `RulesVersion`。
- 联机 20Hz 房间每局逻辑拍数翻倍，回放索引与追帧步数随之增加；单机与历史 10Hz 回放不受影响。
- 客户端飞牌动画与乐观出牌手感需在 Godot 运行态目视确认（无头 `dotnet test` 仅覆盖服务端 20Hz 默认值与握手下发）。
