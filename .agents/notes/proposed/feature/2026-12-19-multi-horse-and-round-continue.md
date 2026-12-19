# Agent Note: 多张翻马庄家起数映射与同构局间确认

Status: proposed — 待代码实施与单测验证；本批先落地设计基线与里程碑规格

## Problem

单局胡牌与局间切换存在三处缺口：

- 规则层当前按物理牌 `tile.Id % 4` 只翻 1 张马牌，无法通过配置调整翻马张数，也与按庄家起数的点数买马口径不一致。
- `GameSession.Flow` 在第 1–7 局 `OnRoundEnded` 后同 tick 直接进入下一局 `DealRound`，单机与联机均会出现「牌瞬间收回并重发」、玩家看不到本局摊牌与翻马结果的问题。
- 桌面没有牌墙实体，旧 T-5 规格里的发牌飞入、摸牌滑动与弃牌飞出缺乏物理起点；选牌金框视觉干扰明显；中央东南西北指示器缺少呼吸提示；胡牌翻马缺少独立的灼烧揭牌面板。

## Decision

本提案覆盖三项耦合改动，代码落地前作为 T-5 与 T-6 的共同规格依据：

1. **多张翻马与庄家起数点数映射（规则语义变更，`RulesVersion` 3 → 4）**：`content/rules.json` 的 `variants` 新增 `horseCount`（默认 `4`；字段省略时按 `1` 兼容，`0` 表示不翻马，负数加载拒绝）。`GameSession.Flow.SettleWinTail` 在自摸与抢杠胡结算时从墙头循环翻至多 `horseCount` 张（墙空即停），座位映射改为 `(bankerSeat + (tile.Type.Rank - 1)) % 4`（1/5/9/东/中 → 庄家，2/6/南/发 → +1，3/7/西/白 → +2，4/8/北 → +3）；每命中赢家 1 张，三家各付 `horseBonus`、赢家 `+3 × horseBonus`（中 `k` 张线性叠加，并置 `ScoreActionType.HorseWinner` 位）。流局不翻马。实施批同步重算 `content/manifest.json` 哈希，严禁手改 `content/tables/*.bytes`。
2. **同构局间确认停顿点（零二进制帧变更，`ProtocolVersion` 保持 2）**：`SessionConfig` 末尾新增 `RoundContinueTimeoutTicks`（默认 `0` 表示关闭、保持原同 tick 切局以保护既有 4-Bot 基准与回归；`> 0` 表示有限超时 tick，联机开房模板默认 `150` = 10Hz 下 15s；`-1` 表示无限等待真人点「继续」，用于单机）。`DecisionKind` 新增 `RoundContinue = 4`：第 1–7 局 `OnRoundEnded` 后若配置非 0，进入同构决策点，权威端仅等待当前处于 `Online`/`Grace` 的真人座提交 `CommandVerb.Pass`（托管 `Bot` 与离线座不阻塞；中途转托管立即释放），全员应答或到达截止 tick 后推进下一局 `DealRound`；第 8 局直接 `OnGameEnded`。该配置通过现有 `WelcomeMessage.Settings` 与 `ReplayHeader.Settings` 的键值 `"roundContinueTimeoutTicks"` 透传，保证权威端、联机镜像端与回放端的 `DecisionId` 严格对齐。
3. **T-5 动效裁剪与火焰翻马面板（纯表现层）**：取消发牌飞入、摸牌滑动、弃牌飞出。保留选牌平滑上浮 `Y - 20px`（0.10s，同步移除金色边框与选中高亮色偏）、弃牌落地后 `ui_sign_discard.png` 牌面上方 6px 上下呼吸循环（0.8s）、中央东南西北指示器呼吸灯（`modulate:a` 循环）、碰/杠/自摸技能触发特效与全套音频联动。胡牌且存在翻马牌时弹出居中 `HorseRevealPanel`，使用程序化 Godot `CanvasItem` Shader 按从左到右错峰（间隔 0.20s，单张 0.45s）从下至上灼烧揭开马牌，中马牌叠金色闪烁框呼吸高亮；全部翻马动画结束后停留 1.0 秒自动收起并进入局间确认画面；流局或墙空无马时跳过翻马面板。回放倍速 `> 1.0x` 或追帧期间调用 `FlushImmediate()` 跳过动画与 1.0 秒停顿。

与既有设计基线的关系：在 [DESIGN](../../../../docs/DESIGN.md) 登记为 **D26**，修订 D20/D23 中关于翻马张数与映射的细节，并在 D25 同构架构下复用既有 `DecisionKind` + `ActionAnswer` 机制承载局间确认（替代 M2.5 T-6 原稿中已废弃的 `RequestKind` / `RequestOpened` / `RequestClosed` 方案）。

## Alternatives considered

- **沿用 1 张翻马与 `tile.Id % 4` 映射**：与用户要求的庄家起数点数买马和多张翻马不符，放弃。
- **使用赢家起数（1/5/9 永远中马）或固定 0 号座起数**：用户确认采用从庄家起数的方位映射，放弃。
- **仅在客户端加 `_paused = true` 假暂停、不改 `GameSession.Flow`**：只能遮挡单机画面，联机客户端仍会在同 tick 收到下一局 `DealRound` 并清掉本局摊牌与马牌，无法根治问题，放弃。
- **新增顶层协议帧或恢复 `RequestOpened`/`RequestClosed`**：违背 D25 同构零 Ask 原则且需升级 `ProtocolVersion`，放弃。
- **使用外部火焰序列帧贴图**：仓库无现成火焰素材且增加资源体量，改用零外部贴图依赖的程序化 `CanvasItem` Shader。
- **保留发牌飞入/摸牌滑动/弃牌飞出**：当前桌面无牌墙实体，飞行起点不成立，放弃。

## Consequences

- **代码与配置影响（后续实施批）**：涉及 `content/rules.json`、`content/manifest.json`、`ContentDocuments.cs`、`ContentCatalog.cs`、`RulesVersion.cs`（3→4）、`SessionConfig.cs`、`IPlayerProxy.cs`、`PlayerProxies.cs`、`LanUiPlayerProxy.cs`、`GameSession.cs`、`GameSession.Flow.cs`、`TcpSessionHost`、`LanHostMode`、`ReplayFormat`/`Startup`/`ReplayView`、`LocalGame.cs`、`LanGame.cs`、`Table.cs`，以及新建 `TableAnimationQueue.cs`、`HorseRevealPanel.cs`。
- **兼容性**：`RulesVersion` 升至 4 后，旧规则版本的回放与联机握手会被按版本策略拒绝；`contentHash` 随 `rules.json` 更新，须同步重算 `content/manifest.json`；`ProtocolVersion` 保持 2 不变，不改二进制帧结构；`RoundContinueTimeoutTicks` 默认 0，既有 4-Bot 性能基准与回归路径零变化。
- **测试影响（后续实施批）**：更新 `HorseScoringHandCalcTests` 及依赖 `RulesVersion` / `contentHash` / 旧翻马口径的测试，新增 `RoundContinueTests` 覆盖 0 关闭、单机 `-1` 等待、联机多真人确认与托管不阻塞、超时自动推进、第 8 局跳过确认。
- **文档落点**：本批同步更新 [DESIGN](../../../../docs/DESIGN.md)、[M2.5 master](../../../../docs/milestones/M2.5-UI成品化.md)、[T-5](../../../../docs/milestones/M2.5/T-5-对局动效层.md) 与 [T-6](../../../../docs/milestones/M2.5/T-6-局间确认与结算面板.md)。代码落地时将本 Note 移至 `implemented/feature/` 并按事实更新状态。
