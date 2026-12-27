# Agent Note: 回放记录并按座位播放真实语音性别

Status: implemented — 在回放文件头 `settings` 中新增可选键 `seatVoices` 记录四座语音性别，覆盖单机、局域网/客户端与服务端三条录制路径；`ReplayPlayer` 优先读取记录值，旧录像缺失时对本地真人座回退到当前语音设置。

## Problem

`ReplayPlayer.VoiceGenderOf(byte seat)` 此前硬编码为 `(seat % 2 == 0) ? Female : Male`，未读取对局时各座真实的语音性别。玩家在单机或联机中选择男声且坐在 0 号位时，回放中始终播放女声，其余座位也与实际对局语音无关。

## Decision

在 `ReplayFormat` 中新增可选 `settings` 键 `seatVoices`（顺序rank 10，紧随 `MatchRulesCodec` 之后；`SettingsKeyCount` 由 10 增至 11），值为逗号分隔的四座小写 `male`/`female`，保持 `.mjr` 格式版本 v2 与既有 302 字节三键金标不变。

- 提供 `ReplayFormat.FormatSeatVoices`、`TryParseSeatVoices` 与 `ResolveSeatVoices` 统一编解码与回退规则。
- 单机录制（`LocalGame.StartSession` → `Startup.CreateRecorder` / `BuildHeader`）、局域网/客户端镜像录制（`LanGame`）与服务端录制（`TcpSessionHost.CreateLobbySession` → `ISessionReplayHook.BeginRecording` → `FileReplayStore.BeginRecording`）统一写入四座真实语音性别。
- `ReplayPlayer._Ready` 调用 `ReplayFormat.ResolveSeatVoices(_source.Header, ClientSettings.Current.VoiceGender, ClientSettings.Current.PlayerName)` 缓存四座语音。
- 若头信息缺少 `seatVoices`（历史 `.mjr` 文件），单真人座直接对该座位应用本地 `ClientSettings.Current.VoiceGender`，多真人座仅对昵称匹配本地 `ClientSettings.Current.PlayerName` 的真人座应用本地语音，其余座位维持奇偶默认回退。

## Alternatives considered

1. 修改 `.mjr` 座位固定段增加 `voiceGender` 字段：放弃，会破坏既有 v2 二进制布局与 302 字节头金标，也会令旧录像无法解码。
2. 仅把 `ReplayPlayer.VoiceGenderOf(0)` 改为读取 `ClientSettings.Current.VoiceGender`：放弃，玩家切换语音设置或观看他人/联机录像时会串音，也无法还原各 Bot 与其他玩家的实际语音。
3. 强制为所有 `ReplayHeader` 写入 `seatVoices`：放弃，会导致已有无参金标样例与未传入语音信息的测试调用失败；设为可选键可保证向后兼容。

## Consequences

新录制的单机、联机客户端与服务端回放均完整保存并按座位还原四座语音性别；旧录像中本地真人座在播放时不再固定误播女声。

`ISessionReplayHook.BeginRecording` 新增带默认值 `= null` 的可选参数 `seatVoiceGenders`，既有实现无需改动即可编译，传入真实四座语音的宿主才会写入 `seatVoices`。
