# Agent Note: 多张翻马庄家起数映射与同构局间确认

Status: implemented — 多张翻马（`RulesVersion = 4`）、同构局间停顿点（`DecisionKind.RoundContinue = 4`）及 T-5 对局动效与火焰翻马面板均已落地并全测通过

## Problem

单局胡牌与局间切换存在三处缺口：

- 规则层此前按物理牌 `tile.Id % 4` 只翻 1 张马牌，无法通过配置调整翻马张数，也与按庄家起数的点数买马口径不一致。
- `GameSession.Flow` 在第 1–7 局 `OnRoundEnded` 后同 tick 直接进入下一局 `DealRound`，单机与联机均会出现「牌瞬间收回并重发」、玩家看不到本局摊牌与翻马结果的问题。
- 桌面没有牌墙实体，旧 T-5 规格里的发牌飞入、摸牌滑动与弃牌飞出缺乏物理起点；选牌金框视觉干扰明显；中央东南西北指示器缺少呼吸提示；胡牌翻马缺少独立的灼烧揭牌面板。

## Decision

已落地三项决策并作为 M2.5 T-5 与 T-6 的共同基线：

1. **多张翻马与庄家起数点数映射（`RulesVersion` 3 → 4）**：`content/rules.json` 的 `variants` 新增 `horseCount: 4`；`ContentDocuments.cs` 与 `ContentCatalog.cs` 新增 `HorseCount`（字段省略且 `horseBonus > 0` 时默认 `1`，`0` 为关闭，越界抛 `ContentLoadException`）。`GameSession.Flow.SettleWinTail` 在自摸与抢杠胡结算时从墙头循环翻至多 `_horseCount` 张（墙空即停），座位映射为 `(bankerSeat + (resolvedHorse.Type.Rank - 1)) % 4`（1/5/9/东/中 → 庄家，2/6/南/发 → +1，3/7/西/白 → +2，4/8/北 → +3）；每命中赢家 1 张调用 `ApplyHorseBonus(winnerSeat, _horseBonus)` 线性叠加（中 `k` 张即三家各付 `k × horseBonus`、赢家 `+3 × k × horseBonus` 并置 `HorseWinner` 位）。流局不翻马。`content/manifest.json` 已重算（`contentHash = 65159eea7a73f70bbbccadaab9e26ad11851adbb65ea4ef93da75a268e60fd9c`），未改动 `content/tables/*.bytes`。
2. **同构局间确认停顿点（`ProtocolVersion` 保持 2）**：`SessionConfig` 末尾新增 `RoundContinueTimeoutTicks`（默认 `0` 关闭保回归、`> 0` 有限超时 tick、`< 0` 无限等待）。`DecisionKind` 新增 `RoundContinue = 4`：第 1–7 局 `OnRoundEnded` 后若非 0，进入 `AskRoundContinue()`，权威端仅等待当前处于 `Online`/`Grace` 的真人座提交 `CommandVerb.Pass`（托管 `Bot` 与离线座不阻塞，中途转托管立即释放），全员应答或到达截止 tick 后推进下一局 `DealRound`；第 8 局直接 `OnGameEnded`。该配置通过 `WelcomeMessage.Settings` 与 `ReplayHeader.Settings` 可选键 `"roundContinueTimeoutTicks"`（非 0 时追加）透传，保证权威端、联机镜像端与回放端 `DecisionId` 严格对齐。`LocalGame` 取 `-1`、`LanHostMode` 默认 `150`（10Hz 下 15s）。
3. **T-5 动效裁剪与火焰翻马面板（纯表现层）**：取消发牌飞入、摸牌滑动、弃牌飞出。落地 `TableAnimationQueue.cs`（碰/杠/自摸技能特效与语音、选牌/弃牌音频联动、`FlushImmediate` / `KillAllTweens`）与 `HorseRevealPanel.cs`（程序化 Godot `canvas_item` Shader 从下至上按 0.20s 错峰、单张 0.45s 灼烧揭开马牌，联动 `SfxKind.CardDown`，中马牌叠金色闪烁框呼吸高亮，全部结束停留 1.0 秒自动收起并回调进入局间确认；流局/墙空跳过）。`Table.cs` 落地选牌平滑上浮 `Y - 20px`（0.10s，无金色边框与色偏）、最新弃牌 `ui_sign_discard.png` 牌面上方 6px 上下呼吸（0.8s）与中央东南西北指示器呼吸灯。追帧与回放 `> 1.0x` 自动抑制并清空动效。

与既有设计基线的关系：在 [DESIGN](../../../../docs/DESIGN.md) 登记为 **D26**，修订 D20/D23 的翻马张数与映射细节，并在 D25 同构架构下复用 `DecisionKind` + `ActionAnswer` 承载局间确认（替代 M2.5 T-6 原稿中的 `RequestOpened` / `RequestClosed` 方案）。

## Alternatives considered

- **沿用 1 张翻马与 `tile.Id % 4` 映射**：与庄家起数点数买马和多张翻马要求不符，放弃。
- **使用赢家起数（1/5/9 永远中马）或固定 0 号座起数**：采用用户确认的庄家起数方位映射，放弃。
- **仅在客户端加 `_paused = true` 假暂停、不改 `GameSession.Flow`**：只能遮挡单机画面，联机客户端仍会在同 tick 收到下一局 `DealRound` 并清掉本局摊牌与马牌，放弃。
- **新增顶层协议帧或恢复 `RequestOpened`/`RequestClosed`**：违背 D25 同构零 Ask 原则且需升级 `ProtocolVersion`，放弃。
- **使用外部火焰序列帧贴图**：仓库无现成火焰素材且增加资源体量，改用零外部贴图依赖的程序化 `CanvasItem` Shader。
- **保留发牌飞入/摸牌滑动/弃牌飞出**：当前桌面无牌墙实体，飞行起点不成立，放弃。

## Consequences

- **代码与配置落点**：`content/rules.json`、`content/manifest.json`、`ContentDocuments.cs`、`ContentCatalog.cs`、`RulesVersion.cs`（4）、`SessionConfig.cs`、`IPlayerProxy.cs`、`PlayerProxies.cs`、`GameSession.cs`、`GameSession.Flow.cs`、`LocalSessionFactory.cs`、`HandshakeMessages.cs`、`TcpSessionHost.cs`、`ReplayFormat.cs`、`ReplayHeader.cs`、`LanHostMode.cs`、`Startup.cs`、`LocalGame.cs`、`LanGame.cs`、`ReplayView.cs`、`ReplayPlayer.cs`、`Table.cs`、`TableAnimationQueue.cs`、`HorseRevealPanel.cs`。
- **兼容性**：`RulesVersion` 升至 4，`contentHash` 更新，旧规则回放与握手按版本策略拒收；金标夹具 `src/Mahjong.Tests/fixtures/replay/20261031.mjr` 已同种子重录（`FrameCount = 707`、`ExpandedFrameCount = 3413`、`Round 6 = [7, -2, -3, -2]`、`FinalStateHash = d390f7259fa3183a4bef8363cad8b884c6af866b36754472dc5fc59c6b1710e7`）；`ProtocolVersion` 保持 2。
- **测试落点**：`RoundContinueTests.cs`（5 例）、`MultiHorseRuleTests.cs`（7 例）；同步更新 `ClientAssetManifestTests.cs`、`ReplayHeaderGoldenTests.cs`、`ReplayGoldenFixture.cs`、`IsomorphicAuthorityRuleParityTests.cs`。
- **文档落点**：[DESIGN](../../../../docs/DESIGN.md)、[replay-format](../../../../docs/specs/replay-format.md)、[M2.5 master](../../../../docs/milestones/M2.5-UI成品化.md)、[T-5](../../../../docs/milestones/M2.5/T-5-对局动效层.md)、[T-6](../../../../docs/milestones/M2.5/T-6-局间确认与结算面板.md)。
