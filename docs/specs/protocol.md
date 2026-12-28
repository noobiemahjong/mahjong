# 游戏协议（TCP，v5）

网络协议契约，改字段需 Note + `protocolVersion` 递增。

传输：TCP，客户端/服务端都用 .NET `System.Net.Sockets` + `System.IO.Pipelines`；**不用 Godot 传输 API**。帧格式固定，不依赖 Godot 类型。

## 0. 版本

- `protocolVersion = 5`、`rulesVersion = 7`；两者在 `Mahjong.Core.Protocol` 的 `ProtocolVersion.Value` / `RulesVersion.Value`（`const ushort`）。
- 改帧/字段/同步原语表 → `protocolVersion + 1`；改规则语义 → `rulesVersion + 1`；改内容/表 → `contentHash` 变。
- 加入时 `protocolVersion`、`rulesVersion` 或 `contentHash` 不匹配 → [§2](#2-握手加入) 的 `Reject(reason=0/1/2)`；回放侧对不匹配 `.mjr` 的拒播是独立路径，见 [replay-format §5](replay-format.md#5-播放规则)，两者互不替代。

## 1. 帧

`[u32 length][u8 type][payload]`；**length = type + payload 字节数**（不含 length）；最大 64KB；小端。

| type | 方向 | 名称 |
|---|---|---|
| 0x01 | C→S | Hello |
| 0x02 | S→C | Welcome |
| 0x03 | S→C | Reject |
| 0x10 | C→S | Command |
| 0x21 | S→C | Sync |
| 0x22 | C→S | Ack |
| 0x23 | S→C | SyncBatch |
| 0x30 | C→S | Resume |
| 0x40 | C→S | Ping |
| 0x41 | S→C | Pong |

## 2. 握手/加入

- C→S `Hello`：`protocolVersion u16, rulesVersion u16, contentHash 32B, playerToken 32B（首次为全 0）, role u8（0 玩家/1 观战）, roomCodeLen u8 + roomCode UTF8（单房间 LAN 可为 0）, passwordLen u8 + password UTF8, nameLen u16 + name UTF8, avatarId u16, voiceGender u8（0 女声/1 男声）`。
- S→C `Welcome`：`selfSeat u8（观战=255）, playerToken 32B（首次加入由服务端生成；Welcome 回显服务端保存的原文，`Resume` 不产生第二次 `Welcome`）, roomCodeLen u8 + roomCode, tickRate u8, settingsCount u16 + (keyLen u16+UTF8 key + valLen u16+UTF8 val)[]`。
- settings 键：`rules`、`turnTimeoutTicks`、`responseTimeoutTicks`、`spectatorLimit`、`omniscientSpectator`（0/1）、`roomCode`。
- S→C `Reject`：`reason u8`：0 protocol、1 rules、2 content、3 room full、4 password、5 token invalid、6 room not found、7 spectator full。
- 握手阶段 5s 超时；失败断开。LAN 房主可固定房间码。

## 3. 命令与同构同步批

- C→S `Command`（21B）：`requestId i64, clientSeq i64, verb u8, slot u16, cardId u16`。
  - `requestId` 为当前决策点 `DecisionId`；verb：1 Discard、2 Pong、3 Kong、4 Win、5 Pass、6 Start（房主）、7 Ready（`slot`: 0 准备、1 取消准备、2 主动离场托管、3 大结算返回房间清除结算位）。
  - `Discard` 与补杠 `Kong` 通过 `slot` 传手牌槽位；服务端按 `(seat, requestId)` 幂等，重复返回上次结果。
- S→C `SyncBatch`（`0x23`）：18B 批头 `[i64 tick][i64 seqBase][u16 count]` + `count` 条紧排记录 `[u8 kind][body]`。
  - 6 条视角流（座 0–3、身份盲观战、全景 255）各自维护严格连续 `Seq`（1, 2, 3...），`seqBase` 为本批首条记录序号，无跳号；带外追帧控制批（`UiAttachMode`）置 `seqBase = 0`，不占流内序号。
  - 四类同步原语（`SyncBatchRecordKind`，全部小端定宽）：

| kind | 名称 | body 布局 | 长度 |
|---|---|---|---|
| 1 | `SyncValue` | `tag u8, value i64, authorityTick i64` | 17B |
| 2 | `CardReveal` | `zone u8, seat u8, slot u16, tileId u16, reason u8` | 7B |
| 3 | `ActionAnswer` | `decisionId i64, seat u8, verb u8, slot u16, authorityTick i64` | 20B |
| 4 | `SeatControl` | `controlKind u8, seat u8, value u8` | 3B |

- `SeatControl.controlKind`：`1 = SeatState`（value 为 0 Online / 1 Grace / 2 Bot / 3 Offline），`2 = UiAttachMode`（value 为 0 Detached / 1 Attached，带外下发）。
- `SyncValue.tag`：`1 = Banker`（首局随机庄家 0–3），`2 = ReplaySeed`（终局公开下发的 8B `ulong` 回放种子位模式；仅在 `OnGameEnded` 之前发布一次，局中绝不下发，供联机客机与观战本地重演全景回放）。
- 零询问模型：协议不含任何询问类数据包；发牌与摸牌的私有 `CardReveal` 只写入可见视角流（本座与全景 255），未摸牌墙牌序不下发；弃牌、副露、抢杠、摊牌与翻马的公开 `CardReveal` 及 `SyncValue`/`ActionAnswer`/`SeatControl` 六流广播；弃牌与抢杠窗口在流程上恒开窗，服务端对无合法动作座位同拍内部置 `Pass`。
- S→C `Sync`（`0x21`）：`kind u8` + payload（小端定宽），承载房间与控制面辅助信号：

| kind | 名称 | payload |
|---|---|---|
| 0 | 庄家 | `seat u8` |
| 1 | 鬼牌 | `tileId u16` |
| 2 | 座位状态 | `seat u8, state u8`（0 在线/1 宽限/2 托管/3 离线） |
| 3 | tick 校准 | `serverTick i64` |
| 4 | 大厅态 | `state u8, players u8, maxPlayers u8, readyMask u8, hostSeat u8, settlingMask u8`（`state` 0 Waiting/1 Playing/2 Closed；`readyMask`/`settlingMask` bit0-3） |
| 5 | 座位档案 | 4 座依次：`occupied u8, isBot u8, avatarId u16, voiceGender u8, nameLen u16 + UTF8 name`（`occupied`/`isBot`/`voiceGender` 取 0/1） |
| 6 | 局间结算态 | `pendingMask u8, readyMask u8`（bit0-3；全 0 表示不在局间等待期） |

- C→S `Ack`：`lastAppliedSeq i64`；每 32 条记录或 200ms 一次。
- 心跳：C→S `Ping` 每 5s；S→C `Pong`；任一侧 15s 无有效帧 → 断开。tick 换算：10Hz → 1 tick = 100ms。

## 4. 重连

- C→S `Resume`：`playerToken 32B, lastAckSeq i64`。
- S→C：不发第二次 `Welcome`；先下发带外 `SyncBatch(seqBase=0, UiAttachMode=Detached)`，从该座视角流 **seq=1** 全量补发 `SyncBatch` 至当前快照末尾，再下发带外 `UiAttachMode=Attached` 与实时 `SyncBatch`；客户端镜像追帧结束后自然与权威停在同一决策点。
- 时序：`Hello` → `Welcome` →（token≠0）`Resume`；`Welcome` 只在 `Hello` 后发一次。
- 座位保留 30s（300 tick）；到期 Bot 接管；玩家回来立即交还，当前未决决策 deadline 重置为完整时长。

## 5. 错误

- 未知 type/长度越界/超大 payload/批内记录非法/握手前发 Command → 断开并记日志。
- 局域网/朋友局明文 TCP；公网 TLS 归公网服务器阶段评估。
