# T-2c 客户端网络镜像与输入接线（实施规格）

状态：见任务表
依赖：[T-2](T-2-传输与会话宿主.md)；视图与输入复用 M0.2 [client §1](../../subsystems/client.md#1-启动与场景)/[§3](../../subsystems/client.md#3-视图投影) 与 M1 回放视图（[M1 T-1](../M1/T-1-SessionStream正式化.md)）
对应 master：[M2](../M2-局域网.md)
验收：L2——build 0 警告、全量单测 0 失败、doc-gate 0 errors；两机（或同机双进程）2 真人 + 2 Bot 完成 ≥1 局并可继续；C1–C10 全过。

## 1 依据与范围

缺口：T-2 §7 只交付占位大厅（`LanHost`/`NetworkLobby`），没有把 `Batch`/`Sync` 帧变成牌桌，也没有把点击变成 `Command` 上行；而 T-3 §3 的客户端 `detached`/`attached`、T-4 §3 的观战投影、T-5 §3 步 2 的「4 行 `LAN JOINED`、首局 `RoundEnded`、连打 8 局」都假定该能力已存在。本任务补这一段，使 LAN 真正可玩；协议零改动（复用 T-2 帧表与 `0x10`–`0x1C` 事件）。

范围：`Batch` 子帧解码；实时视图（事件应用 + 投影 + 渲染）；命令上行与按钮状态；大厅→对局场景切换；房主进程自加入座位 0；`RoomList` 产品入口。不做：观战画面（[T-4](T-4-观战.md)）、重连与追帧（[T-3](T-3-重连与托管.md)）、AOT/L3 与两机九步链（[T-5](T-5-收口.md)）、UI 成品化（M4）。

交付块（供批次拆分，不在此定单元号）：① `BatchCodec` 与 `LanConnection` 抽取；② 视图核心抽取与 `LiveView`；③ `ICommandSink` 与 `NetworkCommandSink`、按钮状态；④ 场景/入口/房主自加入；⑤ 手工链、文档与台账。

## 2 类型与接缝

`BatchCodec` 落 `Mahjong.Core.Protocol`（与服务端 `BatchEncoder` 对称，纯字节、可单测）：

```csharp
namespace Mahjong.Core.Protocol;

public static class BatchCodec
{
    public const int HeaderBytes = 18; // tick i64 + seqBase i64 + count u16
    public static bool TryDecode(ReadOnlySpan<byte> payload, out long tick, out long seqBase, out ushort count);
    public static bool TryReadSubFrame(ReadOnlySpan<byte> payload, int offset, out int consumed, out byte eventType, out ReadOnlySpan<byte> framePayload);
}
```

`Mahjong.Client/Network` 的连接层与输入接缝（从 `NetworkLobby` 抽出，仅追加公开面）：

```csharp
namespace Mahjong.Client.Network;

public sealed class LanConnection : IAsyncDisposable
{
    public byte SelfSeat { get; }             // Welcome.selfSeat；255 = 观战
    public ushort TickRate { get; }
    public long LastAppliedSeq { get; }       // 已应用的最大 seq，Ack 用
    public event Action<long, long, IReadOnlyList<(byte EventType, ReadOnlyMemory<byte> Payload)>>? BatchReceived;
    public event Action<byte, ReadOnlyMemory<byte>>? SyncReceived;   // kind 0–4
    public event Action? Closed;
    public ValueTask SendCommandAsync(CommandMessage command, CancellationToken cancellationToken);
    public ValueTask SendAckAsync(CancellationToken cancellationToken);
}

public interface ICommandSink
{
    bool TrySubmit(CommandVerb verb, ushort slot, ushort cardId, out long requestId);
}

public sealed class NetworkCommandSink(LanConnection connection, Func<long> nextRequestId, Func<long> nextClientSeq) : ICommandSink;
```

`Mahjong.Client/View` 的实时视图：把 `ReplayView` 的「事件应用 → 视图状态」核心抽为 `EventViewCore`，`ReplayView` 与 `LiveView` 共用；`ReplayView` 公开面不变。

```csharp
namespace Mahjong.Client.View;

public sealed class LiveView(ContentCatalog content)
{
    public void ApplyBatch(long tick, long seqBase, IReadOnlyList<(byte EventType, ReadOnlyMemory<byte> Payload)> frames);
    public void ApplySync(byte kind, ReadOnlyMemory<byte> payload);   // 0 庄家/1 鬼牌/2 座位状态/3 tick 校准/4 大厅（本任务不消费 4）
    public void ApplyHistory(IReadOnlyList<StreamFrame> frames);      // T-3 追帧入口，本任务只落接口
    public TableViewState Build(byte viewerSeat);                     // 0–3 旋转；255 归 T-4
    public bool NeedsResync { get; }                                  // seq 缺口置真，禁用输入
}
```

`Mahjong.Client` 的新控制器与场景：`Network/LanGame.cs`、`LanGame.tscn`（实例 `res://Table.tscn`，节点组与 `LocalGame` 同形，不新造牌桌）。

## 3 帧与事件应用

- `Batch`：`BatchCodec.TryDecode` 取 `tick/seqBase/count`；子帧 `seqBase + i` 连续（[protocol §3](../../specs/protocol.md#3-命令事件)）。应用区间 `LastAppliedSeq + 1 .. seqBase + count - 1`；`seq <= LastAppliedSeq` 的重复帧丢弃；缺口置 `NeedsResync`（T-3 追帧接管前显示「同步中」并禁用输入），不跳帧硬应用。
- 事件：`0x10`–`0x19` 沿用 `EventViewCore` 的逐事件规则（[M1 T-1 §2](../M1/T-1-SessionStream正式化.md#2-事件模型与两域映射)）；本任务补齐 `0x1B Reveal`（结算点展示四家手牌）与 `0x1C HandCount`（他家张数唯一来源，2B）；`0x1A` 沿用回放规则。
- 手牌：本座 `Deal`/`HandSync` 给真实牌序列、`Drew` 给真 id；他家 `Drew.tileId = -1`、`Deal`/`HandSync` 只给 count；视图只从本座事件重建本座手牌，他家只显示张数。非法 payload 按回放口径跳过该事件（不抛给宿主）。
- `Sync`：kind 0 庄家、1 鬼牌、2 座位状态（`SeatState` 0–3，用于离线/托管标记）、3 tick 校准（定时器基准）；kind 4 大厅态由大厅层消费，对局中忽略。
- 计时：`TurnStarted.deadlineTick` 与同 tick 的 `Sync kind 3 serverTick` 换算剩余；本地时钟只做 UI 刷新，不推进任何逻辑。

## 4 输入上行

- 唯一出口 `ICommandSink.TrySubmit`：`InputRouter` 改为注入 sink（保留 `new InputRouter(GameSession, byte)` 重载走 `LocalCommandSink`，单机零行为变化）；`NetworkCommandSink` 组 `CommandMessage(requestId, clientSeq, verb, slot, cardId)` 经 `FrameCodec.WriteCommand` 直写帧，不经 `InputRouter` 以外的路径。
- `requestId` 每连接从 1 单调；`clientSeq` 每连接从 1 单调 int64；`verb` 只发 1–5，大厅 6/7 仍由 `NetworkLobby` 直写（T-2）。
- 按钮态：当前 `RequestOpened` 目标本座且 `allowedVerbs` 含该 verb 才可点；发送后同一 `requestId` 期间禁点，直到 `RequestClosed`；无本地预测、不回滚。
- 不做：命令确认回执（v1 无回执帧）、输入排队重发、离线预测。

## 5 场景与入口

- 普通启动：`Startup.tscn` 增最小菜单（单机 / 局域网 / 退出），单机仍进 `res://LocalGame.tscn`；「局域网」进 `res://Network/RoomList.tscn`。`RoomList.JoinRequested` → `RoomJoinClient`（`EndPoints` 顺序、2s/5s、首个 `Welcome` 即定）→ `NetworkLobby`（大厅）→ `Playing` 后切 `res://LanGame.tscn`，连接不重建。
- `--host`：`Bind`+`Start` 打印 `LAN HOST READY port=<p>` 后，宿主进程以回环再建一个客户端连接 `127.0.0.1:<p>`（`Hello` 全字段、token 全 0、role=0），座位 0 即房主；Welcome 后房主窗口同样进 `LanGame`，由该连接发 verb 6 开局。自加入 5s 内失败 → 一行 stderr + 退出 1（复用 T-2 握手超时口径）。
- `--join`：直连；`--spectate`：只到大厅并保持连接，观战画面归 T-4。
- 对局结束：`GameEnded` 后显示结算，回大厅或退出；重开房/重连归 T-3。

## 6 判据 C1–C10

| 编号 | 判据（可脚本核或固定手工出口） |
|---|---|
| C1 | `BatchCodec.TryDecode`：18B 头、`tick/seqBase/count` 小端、子帧切片、截断/超限返回 false；`BatchDecodeTests` 全绿 |
| C2 | 实时视图覆盖 `0x10`–`0x1C` 与 `Sync` 0–3；M1 金标回放用例全绿（视图核心抽取不回归） |
| C3 | 本座手牌仅由本座 `Deal/HandSync/Drew` 重建；他家只有张数（`0x1C`）；`0x1B` 只在结算点展示 |
| C4 | `seqBase + i` 连续应用、重复/回退帧丢弃、缺口置 `NeedsResync` 且不硬跳 |
| C5 | 点击只发 verb 1–5；`requestId > 0`、`clientSeq` 单调；仅本座 open request 的 `allowedVerbs` 可点；同请求禁重复点 |
| C6 | 每批 Ack（`seqBase + count - 1`）、5s Ping；与 T-2 宿主无 ack 越界、无 15s 判死 |
| C7 | 普通启动菜单→`RoomList`→加入→大厅→对局；`--host` 自加入座位 0 且可 Start；`--join` 直连；`--spectate` 只到大厅 |
| C8 | 两机（或同机双进程）2 真人 + 2 Bot 完成 ≥1 局（`RoundEnded` → 第 2 局 `RoundStarted`），桌面手牌/弃牌/副露/分数与输入一致 |
| C9 | 单机 `LocalGame`、`--smoke`/`--autoplay`、M1 回放播放与金标不回归；全量单测 0 失败 |
| C10 | 范围守门：不新增帧类型与 `CommandVerb`（1–5）、不改 T-2 信任边界；无观战画面/无重连追帧/无 AOT |

## 7 测试矩阵

路径相对 `src/Mahjong.Tests/`；客户端实现不可被 `Mahjong.Tests` 引用（D-M2-02），客户端逻辑用 Godot 探针 + 手工链取证，不写假单测。

| 文件/证据 | 断言点 | 用例数 |
|---|---|---|
| `Session/Network/BatchDecodeTests.cs` | 18B 头金标、count=0、截断、子帧切片、大 payload、往返（`BatchEncoder`↔`BatchCodec`） | 6 |
| M1 `Session/Replay/*`（既有，回填） | 视图核心抽取后金标回放、跳过损坏、批次展开全绿 | 既有全量 |
| Godot 探针（`.agent-work/<本批>/evidence/`） | 双窗口 2 人 + 2 Bot：桌面一致、按钮态、Ack 无掉线、`0x1B/0x1C` 展示 | 截图 + 日志 |
| 手工链（§8） | C8 的 ≥1 局与继续 | 记录 |

## 8 手工验收链

同机双进程可替代两机（IP 用 `127.0.0.1`），两机时第二条换内网 IP；期望标记与 T-5 §1 同拼写。

| 步 | 操作 | 期望 |
|---|---|---|
| 1 | 机器 A `--host --room ABCDEF --discovery-port 47777 --game-port 5001` | 1 行 `LAN HOST READY port=5001`；房主窗口 `LAN JOINED seat=0` 并进牌桌 |
| 2 | 机器 B 普通启动 → 局域网 → 列表点 `Join`（或 `--join <ip> --game-port 5001`） | `LAN JOINED seat=1`；大厅见人数 2/4、房主 0 |
| 3 | A 点「开始对局」（房主座 verb 6） | 两窗口进牌桌；`Sync kind 4` 转对局中；其余座位由 Bot 补齐 |
| 4 | 双方按提示出牌/响应 | 手牌、弃牌、副露、分数四端一致；按钮只在允许时亮 |
| 5 | 打至 `RoundEnded` 并进入第 2 局 | 结算显示、`RoundStarted` 后继续；无断线、无 ack 越界 |

## 9 实施前置与文档登记

前置（缺一不开工）：T-2 的 `FrameCodec`/`BatchEncoder`/`SyncEncoder`/`LanHostMode`/`RoomJoinClient`/`NetworkLobby`；M0.2 的 `Table`/`TableViewState`/`InputRouter`/`ClickRouter`；M1 的 `ReplayView` 与金标回放；`RoomList`（T-1）与 `JoinRequested/OnConnectResult`。

文档登记：`docs/architecture.md` Seam（客户端镜像与输入出口）、`docs/subsystems/client.md`（局域网对局控制器与命令 sink）、`docs/cookbook/lan.md`（T-5 建页时并入手工链）、本页、M2 master 任务表与结果、预算 json/baseline、变异台账续号（结果「未跑」）、AOT 入口登记归 T-5。

跨页：T-5 §3 步 1/步 2 与 §6 A-1 依赖本任务的 `RoomList` 入口与对局链；T-5 页为既有交付物，不改其本体，差异记 `CR-M2T2C-01` 报用户，待收口批次统一更新依赖与措辞。

## 10 与相邻任务的边界

- T-3：`detached/attached`、`GetFramesFrom(1)` 全量重放与 `RequestOpened` 补齐、deadline 重置由 T-3 实现；本任务只留 `ApplyHistory` 入口与两个状态位。
- T-4：观战画面、身份盲/全知投影（`Project(...,255)`）、`Spectator.tscn` 归 T-4；本任务观战只到大厅。
- T-5：两机九步链、两房隔离、AOT/L3、`docs/subsystems/network.md` 与 `cookbook/lan.md`、M2 结果归 T-5。

## 实施记录

未开工。
