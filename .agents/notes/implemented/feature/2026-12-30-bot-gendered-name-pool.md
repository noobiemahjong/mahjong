# Agent Note: Bot 按头像性别使用预设名称池

Status: implemented — 单机、联机与回放头统一改用按头像性别划分的 Bot 预设名称池，替代「电脑x」与联机空名。

## Problem

Bot 身份已通过 `IsBot` 与独立动画角标视觉标识，与真人托管解耦，但名称仍存在三处不一致：单机牌桌与回放头固定使用「电脑1/2/3」，联机服务端 `SeatProfileEntry.Name` 为 Bot 留空导致牌桌回退「下家/对家/上家」，联机回放头则回退「电脑x」。名称不再承担区分 Bot 的职责，使用性别与头像不匹配的占位名会削弱牌局感。

## Decision

- 新增 `src/Mahjong.Session/Settings/BotNamePool.cs`，保持现有真人词库 `PlayerNamePool` 不变。词库含 `MaleNames` 与 `FemaleNames` 各 20 项（粤味日常 + 趣味网名混合，2–4 字，互不重叠且与 `PlayerNamePool.Names` 不交），按 `VoiceGenders.ForAvatar(avatarId)` 匹配。
- 抽取时避开同桌已占用昵称（含真人与已分配 Bot）；整池均被排除时回退全池随机。全流程零协议线格式变更，零反射，保持 NativeAOT 兼容。
- 联机模式由服务端 `TcpSessionHost.AssignBotProfiles()` 权威分配 Bot 昵称并写入 `SeatProfileEntry.Name` 广播给玩家与观战者；联机回放头沿用该字段。客户端 `LanGame.ApplySeatProfilesToArrays` 去除 `!entry.IsBot` 限制，旧协议或空串仍保留相对方位/「电脑x」兜底。
- 单机模式 `LocalGame.AssignBotProfiles()` 同批生成不重复的头像、语音性别与昵称，牌桌、结算面板与回放头共用同一份数据；`Startup.CreateRecorder` / `BuildHeader` 增加可选 `seatNames` 与 `seatAvatarIds` 参数，缺失时保留原有回退。

## Alternatives considered

- 复用 `PlayerNamePool` 而不分男女：无法与头像性别对应，且词库偏向无性别区分的趣梗，随机到明显不匹配组合时观感较差。
- 仅在客户端渲染层随机起名：联机各端与观战者看到的名字不一致，且与回放头脱节。
- 改动 `PlayerNamePool` 为分性别词库并联动真人随机昵称：超出本次优化范围，且改变真人玩家点击骰子的既有行为。
- 仅替换牌桌展示而不改回放头：回放列表与播放界面仍显示「电脑1/2/3」，单机/联机行为不统一。

## Consequences

- 正向：单机、联机（含观战）与新录制的回放在 Bot 头像、语音性别与昵称上完全一致，不再出现「电脑x」占位名。
- 约束：结算表与回放列表等场景继续依赖 `IsBot` 标识区分 Bot 与真人；历史旧回放与空 `Name` 协议包仍按原有兜底逻辑展示。
