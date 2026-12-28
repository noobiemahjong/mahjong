# Agent Note: 联机局间结算与大结算状态可见性

Status: implemented — 协议升至 v5，经 `0x21 Sync` 控制面暴露局间结算与大结算等待状态。

## Problem

联机局间结算时，玩家点「继续」后弹窗保持打开仅置灰按钮，遮挡牌桌且客机不知道仍在等待哪些座位。大结算自动回房（`ReturnToLobbyOnGameEnd`）后，大厅立刻切回 `Waiting`，先回房的玩家无法区分其余座位是在看终局结算还是已回到房间未准备。

## Decision

- 升级 `ProtocolVersion` 为 `5`（`RulesVersion` 保持 `7`、`.mjr` `formatVersion` 保持 `2`），不修改 `0x23 SyncBatch` 四类同步原语，仅扩展 `0x21 Sync` 控制面。
- 局间结算：新增 `Sync kind 6`（`RoundContinueStatePayload`：2 字节 `pendingMask u8, readyMask u8`）。`GameSession` 在权威端 `AskRoundContinue()` 维护并经 `RoundContinueStateChanged` 推送变化（区分主动提交 `Pass` 与中途托管/离线）；`TcpSessionHost` 广播给全体已握手连接（含观战）并在重连/中途观战追帧完成后补发当前值。`LanGame` 点「继续」或观战点「关闭」后收起 `RoundResultDialog`，状态栏展示 `等待其他玩家继续 (Xs)`，并在在线玩家头像旁以 `结算中`（暖色）/ `已准备`（绿色）胶囊展示状态；Bot/托管/离线座保留原标记，不提供重开结算弹窗入口。
- 大结算回房：`Sync kind 4`（`LobbyStatePayload`）从 5 字节扩为 6 字节，末尾追加 `settlingMask u8`。`LobbyState.ResetToWaiting(markSeatedAsSettling: true)` 在终局复位时标记在线真人座；复用 `Command` verb 7（`LobbyVerbs.Ready`）新增 `slot = 3`（`ReadySlotReturnToLobby`），客户端切入 `NetworkLobby`/`LanHost` 时上报清位。服务端 `TryStart` 对其他座位仍在 `settlingMask` 时拒绝 `Start`，收到某座 `Ready`/`Start`/`Leave` 时顺带清除该座自身结算位。大厅卡片对结算中玩家隐藏准备勾并显示 `结算中` 或 `房主 · 结算中`。

## Alternatives considered

- **把结算等待态塞进 `0x23 SyncBatch`**：会影响同构流序列与 `.mjr` 格式版本，而结算等待 UI 属瞬态控制面信息，不参与 `GameState` 与 `StateHash`，故走 `0x21 Sync`。
- **保持弹窗打开并在弹窗内列出等待玩家**：仍然遮挡牌桌复盘视野，未解决用户希望关闭弹窗看牌桌与座位状态的核心诉求。
- **仅在客户端禁用「开始对局」不做服务端门禁**：无法防御竞态或异常客户端强开下一场把仍在看大结算的玩家直接拉走。

## Consequences

- `ProtocolVersion` 从 `4` 升至 `5`，与旧版客户端/回放互不兼容，金标夹具 `20261031.mjr` 需随版本重录。
- 局间结算与大结算回房都可直观区分「结算中」与「已准备/已入座」，观战者亦可关闭局间结算观察牌桌。
- 大结算后仍有他人停留在结算界面时，服务端硬拒绝 `Start`；若某座断线或发来 `Ready`/`Start`，结算位自动清除不会死锁房间。
