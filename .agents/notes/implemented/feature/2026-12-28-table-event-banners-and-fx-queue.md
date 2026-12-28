# Agent Note: 对局事件中央横幅（跟庄/十二张落地）与 FIFO 动效队列

Status: implemented — `ui_Follow_Discard.png` / `ui_Twelve_Cards.png`、`IPresentationSink` 两项新事件、`TableAnimationQueue` FIFO 串行队列与中央横幅及三端接入已落地

## Problem

- 首轮跟庄（四家连打同牌种、庄家赔三家）与十二张落地承包锁定（第 4 副明副露落地）是局中关键局势事件，此前仅在局末结算面板体现，对局过程中缺少即时视觉提醒。
- `TableAnimationQueue.PlaySkillFx` 直接并发创建特效节点；若通过硬编码延迟错开紧跟在碰/杠后的提醒动画，时序脆弱且难以维护。

## Decision

1. **美术资源（狂野行草上黑下红书法大字）**：
   - 经 `image-generator` 生成「十二张落地」与「跟庄」两张 `#103C2C` 底色预览图（向右上方微斜、上黑下红纵向渐变、极细暖金/象牙白轮廓光、飞白与墨点）。
   - 抠图导出透明 PNG（统一高 `220px`、`pad=8`）：`art/skills/ui_Twelve_Cards.png`（`466×220`）与 `art/skills/ui_Follow_Discard.png`（`391×220`），双端同步并登记至 `content/art/manifest.json`（PNG `283→285`，总计 `287→289`）。
2. **表现回调扩展（零协议/回放格式变更）**：
   - `IPresentationSink` 新增带空默认实现的 `OnFirstRoundFollowDiscard(byte bankerSeat)` 与 `OnTwelveCardsContractArmed(byte winnerSeat, byte payerSeat)`；`NullPresentationSink` 显式空实现，`DetachablePresentationSink` 在追帧静默期自动抑制。
   - `GameSession.Flow` 在首轮跟庄记账后与 `CommitResponseSkill` 第 4 副明副露落地且 `TryGetTwelveCardsPayer` 成立时触发对应回调。
3. **FIFO 串行动画队列与横幅动效**：
   - `TableAnimationQueue` 新增 `_fxQueue` 与 `_isPlayingQueuedFx`：`PlaySkillFx` 与新增 `PlayTableBanner(TableBannerKind, string)` 统一入队，前一项主时长结束时自动出队下一项；`KillAllTweens()` / `FlushImmediate()` 一并清空队列并复位标记。
   - `PlayTableBanner` 在牌桌中央偏上 `(0.50, 0.44)` 执行「左进淡入（`0.28s`）→ 居中停留微移（`1.15s`）→ 右出淡出（`0.28s`）」，下方衬深墨金边细横带与 `UiFont` 暖白/浅金副标题说明赔偿/承包对象。
4. **三端接入**：`LocalGame`、`LanGame`（追帧期不暂停）及 `ReplayView`/`ReplayPlayer`（仅 `speed <= 1.0` 播放）均已接入。

## Alternatives considered

- **为横幅单独引入中文毛笔 TTF 字体**：完整中文字体体积大（数 MB），且难以表现真实干湿飞白与与技能同源的狂野墨迹，放弃。
- **在碰/杠后硬编码固定延迟播十二张落地横幅**：时序与动画实际时长脱节且易与连续技能撞车，改为统一 FIFO 动画队列。

## Consequences

- `ProtocolVersion`、`RulesVersion` 与 `contentHash` 均不变，不破坏既有回放与联机兼容。
- `ClientAssetManifestTests` 更新为 `285` PNG / `289` art 总数；`PresentationSinkDetachTests` 覆盖 13 个回调（含新增 2 项）。
