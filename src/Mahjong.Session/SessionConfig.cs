using Mahjong.Core.Rules;

namespace Mahjong.Session;

/// <summary>
/// 本地会话配置：真人座位、Bot 数、tick 率、两类超时、断线宽限与玩法规则。
/// 只承载配置值，不在本类型内校验；合法组合与数值范围由 <see cref="GameSession"/> 构造时统一校验。
/// </summary>
/// <param name="HumanSeat">单个真人座位 0–3；<c>null</c> 表示没有（或改由 <paramref name="HumanSeats"/> 给出）。</param>
/// <param name="BotCount">Bot 数；必须等于 4 减去真人座位数。</param>
/// <param name="TickRate">每秒逻辑 tick 数，至少 1；Bot 延迟按它换算。</param>
/// <param name="TurnTimeoutTicks">出牌/自摸等待的回合超时 tick，至少 1。</param>
/// <param name="ResponseTimeoutTicks">弃牌响应窗口超时 tick，至少 1。</param>
/// <param name="GraceTicks">断线宽限 tick，默认 300（10Hz 下 30 秒）；<see cref="GameSession.SetSeatOffline"/> 未显式给值时按它计。</param>
/// <param name="HumanSeats">多真人座位集合；<c>null</c> 由 <paramref name="HumanSeat"/> 推导，非 null 时必须与 <paramref name="HumanSeat"/> 一致。</param>
/// <param name="RoundContinueTimeoutTicks">第 1–N-1 局局末停顿等待 tick：<c>0</c> 关闭（同 tick 切局），<c>&gt; 0</c> 有限超时，<c>&lt; 0</c> 无限等待真人提交 <c>Pass</c>。</param>
/// <param name="Rules">可选玩法规则（鬼牌/牌池/局数/马数）；为 null 时从 <c>ContentCatalog</c> 派生缺省规则。</param>
public sealed record SessionConfig(
    byte? HumanSeat,
    byte BotCount,
    int TickRate = 10,
    int TurnTimeoutTicks = 600,
    int ResponseTimeoutTicks = 150,
    int GraceTicks = 300,
    IReadOnlySet<byte>? HumanSeats = null,
    int RoundContinueTimeoutTicks = 0,
    MatchRules? Rules = null);
