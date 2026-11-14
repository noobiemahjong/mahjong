# 游戏协议（TCP，v1）

状态：M2 实现；网络协议契约，改字段需 Note + `protocolVersion` 递增。
传输：TCP（v1），客户端/服务端都用 .NET `System.Net.Sockets` + `System.IO.Pipelines`；**不用 Godot 传输 API**。帧格式固定，不依赖 Godot 类型。

## 0. 版本

- `protocolVersion = 1`、`rulesVersion = 2`；两者在 `Mahjong.Core.Protocol` 的 `ProtocolVersion.Value` / `RulesVersion.Value`（`const ushort`），定义见 [T-1 §7](../milestones/M1/T-1-SessionStream正式化.md#7-版本常量与协议落点)。
- 改帧/字段/事件表 → protocolVersion+1；改规则语义 → rulesVersion+1；改内容/表 → contentHash 变。M0.3 的规则变体与 `dealerStreak` 只改规则语义，故 `rulesVersion` 1→2，帧格式与 eventType 表不动。
- 加入时 `rulesVersion` 或 `contentHash` 不匹配 → [§2](#2-握手加入) 的 `Reject(reason=1)`（rules）或 `Reject(reason=2)`（content）；回放侧对旧 `.mjr` 的拒播是另一条路径，见 [replay-format §5](replay-format.md#5-播放规则)，两者互不替代。

## 1. 帧

`[u32 length][u8 type][payload]`；**length = type + payload 字节数**（不含 length）；最大 64KB；小端。

| type | 方向 | 名称 |
|---|---|---|
| 0x01 | C→S | Hello |
| 0x02 | S→C | Welcome |
| 0x03 | S→C | Reject |
| 0x10 | C→S | Command |
| 0x20 | S→C | Batch |
| 0x21 | S→C | Sync |
| 0x22 | C→S | Ack |
| 0x30 | C→S | Resume |
| 0x40 | C→S | Ping |
| 0x41 | S→C | Pong |

## 2. 握手/加入

- C→S `Hello`：`protocolVersion u16, rulesVersion u16, contentHash 32B, playerToken 32B（首次为全 0）, role u8（0 玩家/1 观战）, roomCodeLen u8 + roomCode UTF8（单房间 LAN 可为 0）, passwordLen u8 + password UTF8, nameLen u16 + name UTF8, avatarId u16`。
- S→C `Welcome`：`selfSeat u8（观战=255）, playerToken 32B（首次加入由服务端生成；Welcome 回显服务端保存的原文，`Resume` 不产生第二次 `Welcome`）, roomCodeLen u8 + roomCode, tickRate u8, settingsCount u16 + (keyLen u16+UTF8 key + valLen u16+UTF8 val)[]`。
- settings 键（v1）：`rules`、`turnTimeoutTicks`、`responseTimeoutTicks`、`spectatorLimit`、`omniscientSpectator`（0/1）、`roomCode`。
- S→C `Reject`：`reason u8`：0 protocol、1 rules、2 content、3 room full、4 password、5 token invalid、6 room not found、7 spectator full。
- 握手阶段 5s 超时；失败断开。`roomCode/password` 由 HTTP 建房/加入流程获得（M3）；LAN 房主可固定房间码。

## 3. 命令/事件

- C→S `Command`：`requestId i64, clientSeq i64, verb u8, slot u16, cardId u16`。
  - verb：1 Discard、2 Pong、3 Kong、4 Win、5 Pass、6 Start（房主）、7 Ready。
  - 服务端按 `(seat, requestId)` 幂等；重复返回上次结果。
- S→C `Batch`：`tick i64, seqBase i64, count u16, (eventType u8, payload)[]`；`seqBase` 为本批第一帧 seq，客户端可算后续 seq。
- `eventType` 与 [T-1 §2 两域映射表](../milestones/M1/T-1-SessionStream正式化.md#2-事件模型与两域映射) 的 `eventType` 列、[§1 `StreamEventKind`](../milestones/M1/T-1-SessionStream正式化.md#1-类型与接口) 数值一致：0x10 RoundStarted、0x11 TurnStarted、0x12 Drew、0x13 Discarded、0x14 Meld、0x15 RequestOpened、0x16 RequestClosed、0x17 RoundEnded、0x18 GameEnded、0x19 SeatStateChanged、0x1A HorseRevealed、0x1B Reveal、0x1C HandCount。payload 字段以 [M0.2 T-5](../milestones/M0.2/T-5-本地会话.md) 与 [M0.3 T-1 §4](../milestones/M0.3/T-1-规则表与数值定稿.md#4-事件协议回放字段总表) 为权威。
- `0x1A` 对应本地 `SessionEventKind.HorseRevealed = 13`，payload 为 `horseSeat u8, tileId u16`（3B），公开事件、四座与观战者同载荷；本地 `Deal=3`/`HandSync=4` 不占顶层帧类型，只作 `Batch` 子帧 `0x03`/`0x04`（回放档只收 `0x03`，实时档两者都收）。两域映射的唯一家是 [M0.3 T-1 §4](../milestones/M0.3/T-1-规则表与数值定稿.md#4-事件协议回放字段总表)。
- `0x1B` 对应本地 `SessionEventKind.Reveal = 14`，payload 为 `seat u8, count u8, (tileId u16)[]`（`count` 与本座手牌序列一致）；结算点逐座 emit（胡牌按赢家、流局四家全发），四座与两档观战同载荷。
- `0x1C` 对应 `SessionEventKind.HandCount = 15`，payload 为 `seat u8, count u8`（2B），是远端张数的独立来源：玩家张数由子帧 `0x03`/`0x04` 的 `count` 起算，`0x1C` 到达则覆盖；四座与两档观战同载荷。
- 手牌子帧 `0x03`/`0x04` 两种形态：`seat` 的牌面对本流可见时 `seat u8, count u8, (tileId u16)[]`（2 + 2×count），他座与两档观战只有 `seat u8, count u8`（2B，与 `0x1C` 同布局、`count` 不参与长度）；两者都是 `Batch` 子帧、不占顶层帧类型。子帧没有长度前缀，**帧长由接收方按该流可见性策略判定，线上字节不变**——发送端按同一判据选形态，不新增形态标记。
- S→C `Sync`：`kind u8` + payload，五种 kind（字段小端定宽）：

| kind | 名称 | payload |
|---|---|---|
| 0 | 庄家 | `seat u8` |
| 1 | 鬼牌 | `tileId u16` |
| 2 | 座位状态 | `seat u8, state u8`（0 在线/1 宽限/2 托管/3 离线） |
| 3 | tick 校准 | `serverTick i64` |
| 4 | 大厅态 | `state u8, players u8, maxPlayers u8, readyMask u8, hostSeat u8`（`state` 0 Waiting/1 Playing/2 Closed，`GameEnded` 后转 2；`readyMask` bit0-3） |
- C→S `Ack`：`lastAppliedSeq i64`；每 32 帧或 200ms 一次。
- 心跳：C→S `Ping` 每 5s；S→C `Pong`；任一侧 15s 无有效帧 → 断开。tick 换算：10Hz → 1 tick=100ms。

## 4. 重连

- C→S `Resume`：`playerToken 32B, lastAckSeq i64`。
- S→C：不发第二次 `Welcome`；从 **seq=1** 全量重放该座位流（v1 无 checkpoint），末尾补 `RequestOpened`（若有）。
- 时序：`Hello` → `Welcome` →（token≠0）`Resume`；`Welcome` 只在 `Hello` 后发一次，`Resume` 不产生 `Welcome`。
- 座位保留 30s（300 tick）；到期 Bot 接管；玩家回来立即交还，deadline 重置为完整时长。

## 5. 错误

- 未知 type/长度越界/超大 payload/握手前发 Command → 断开并记日志。
- 不加密（v1 局域网/朋友局）；公网 TLS 在 M3 评估。
