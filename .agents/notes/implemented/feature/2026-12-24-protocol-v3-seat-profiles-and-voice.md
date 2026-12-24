# Agent Note: 协议 v3 新增语音性别与四座档案同步

Status: implemented — Hello 增加 voiceGender 字段，新增 Sync kind 5 同步四座昵称、头像与语音性别

## Problem

局域网大厅与牌桌此前没有把房主和各真人玩家的昵称、头像与语音性别广播给其他端，客户端只能显示占位名并统一使用本机语音性别播放所有玩家的出牌与技能语音。

## Decision

将 `ProtocolVersion.Value` 从 `2` 升到 `3`，在 `Hello` 末尾追加 `voiceGender u8`（`0` 女声、`1` 男声），并新增 `Sync kind 5`（`SyncKinds.SeatProfiles`）携带固定 4 座的 `(occupied u8, isBot u8, avatarId u16, voiceGender u8, nameLen u16 + UTF8 name)`。宿主在玩家入座、离座、重连、观战加入与开局时通过 `SeatProfilesCodec` 下发；开局时由宿主为 Bot 补位随机分配不重复头像与语音性别（`Name` 留空由客户端回退相对方位名）。

客户端 `AudioManager`、`Table` 与 `TableAnimationQueue` 按出牌/技能所在座位的 `VoiceGender` 播放语音；单机模式同样在开局时为 3 个 Bot 随机分配头像与语音性别。

## Alternatives considered

- **不升 `protocolVersion`，将性别复用进 `avatarId` 高位**：破坏字段语义并增加编解码心智负担，且仍需解决昵称/头像同步。
- **只加 `Sync kind 5` 同步昵称头像，语音性别不进协议**：无法实现各端听到同一真人或同一 Bot 的一致男/女声。

## Consequences

- `protocolVersion` 升至 `3`，与旧 `protocolVersion = 2` 客户端与 `.mjr` 回放头不再兼容；金标回放夹具 `20261031.mjr` 需同步更新协议版本号。
- 大厅、牌桌、单局结算与终局结算统一消费 `Sync kind 5` 的真人昵称与头像。
