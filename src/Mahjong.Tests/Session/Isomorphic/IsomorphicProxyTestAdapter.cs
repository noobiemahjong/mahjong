using Mahjong.Core.Flow;
using Mahjong.Core.Rules;
using Mahjong.Session;
using Mahjong.Session.Sync;

namespace Mahjong.Tests.Session.Isomorphic;

/// <summary>
/// 旧测试策略视角下的请求快照，供 <see cref="IsomorphicProxyTestAdapter"/> 在单一
/// <see cref="DecisionKind.TurnAction"/> 内做显式两步桥接（Win → Discard）。
/// </summary>
public readonly record struct LegacyRequestView(
    long DecisionId,
    byte Seat,
    RequestKind Kind,
    AllowedVerbs Allowed,
    long StartTick,
    long DeadlineTick,
    Tile? TargetTile);

/// <summary>旧规则回归测试策略委托；返回 <c>null</c> 表示不提交（用于测试超时）。</summary>
public delegate GameCommand? LegacyRequestPolicy(LegacyRequestView request);

/// <summary>
/// 既有规则回归测试的两步桥接适配器：
/// 在单一 <see cref="DecisionKind.TurnAction"/> 回调内，若当前手牌可自摸，先以 <see cref="RequestKind.Win"/>
/// 调用旧策略，返回 <c>Win</c>/<c>Kong</c> 直接提交；返回 <c>Pass</c> 则继续以 <see cref="RequestKind.Discard"/>
/// 调用旧策略并提交结果。弃牌响应与抢杠响应分别桥接为 <see cref="RequestKind.Pong"/> 与 <see cref="RequestKind.RobbingKong"/>。
/// </summary>
public sealed class IsomorphicProxyTestAdapter : IPlayerProxy
{
    private readonly Func<long> _currentTickProvider;
    private readonly int _submitDelayTicks;
    private bool _hasPending;
    private long _dueTick;
    private GameCommand _pendingCommand;

    /// <summary>构造绑定指定座位的两步桥接测试代理。</summary>
    /// <param name="seat">固定座位 0–3。</param>
    /// <param name="currentTickProvider">当前逻辑 tick 提供器（不读墙钟）。</param>
    /// <param name="policy">旧式请求策略；可在运行中动态替换。</param>
    /// <param name="submitDelayTicks">提交延迟 tick 数，默认 1（模拟旧驱动器下一 tick 生效）。</param>
    public IsomorphicProxyTestAdapter(
        byte seat,
        Func<long> currentTickProvider,
        LegacyRequestPolicy? policy = null,
        int submitDelayTicks = 1)
    {
        if (seat >= GameState.PlayerCount)
        {
            throw new ArgumentOutOfRangeException(nameof(seat), seat, "座位必须在 0–3。");
        }

        ArgumentNullException.ThrowIfNull(currentTickProvider);
        ArgumentOutOfRangeException.ThrowIfNegative(submitDelayTicks);

        Seat = seat;
        _currentTickProvider = currentTickProvider;
        Policy = policy;
        _submitDelayTicks = submitDelayTicks;
    }

    /// <inheritdoc />
    public byte Seat { get; }

    /// <summary>当前生效的旧式策略委托；为 null 时不提交命令。</summary>
    public LegacyRequestPolicy? Policy { get; set; }

    /// <summary>记录已收到的所有 <see cref="DecisionContext"/>，便于断言决策点语义。</summary>
    public List<DecisionContext> ObservedDecisions { get; } = [];

    /// <inheritdoc />
    public void BeginDecision(in DecisionContext context, GameState localState, ICardAndSkillVerifier verifier)
    {
        ArgumentNullException.ThrowIfNull(localState);
        ArgumentNullException.ThrowIfNull(verifier);

        ObservedDecisions.Add(context);
        _hasPending = false;

        if (Policy is null)
        {
            return;
        }

        GameCommand? resolved = context.Kind switch
        {
            DecisionKind.TurnAction => BridgeTurnAction(in context, localState, verifier),
            DecisionKind.DiscardResponse => BridgeDiscardResponse(in context, localState, verifier),
            DecisionKind.RobbingKongResponse => BridgeRobbingKong(in context),
            _ => null,
        };

        if (resolved is GameCommand command)
        {
            _pendingCommand = command;
            _dueTick = context.StartTick + _submitDelayTicks;
            _hasPending = true;
        }
    }

    /// <inheritdoc />
    public bool TryPollSubmission(long decisionId, out GameCommand command)
    {
        if (_hasPending && _pendingCommand.RequestId == decisionId && _currentTickProvider() >= _dueTick)
        {
            command = _pendingCommand;
            _hasPending = false;
            return true;
        }

        command = default;
        return false;
    }

    /// <inheritdoc />
    public void EndDecision(long decisionId)
    {
        if (_hasPending && _pendingCommand.RequestId == decisionId)
        {
            _hasPending = false;
        }
    }

    /// <summary>显式两步桥接：可自摸时先问 Win，返回 Win/Kong 直接提交，返回 Pass 再问 Discard。</summary>
    private GameCommand? BridgeTurnAction(in DecisionContext context, GameState localState, ICardAndSkillVerifier verifier)
    {
        PlayerState player = localState.Players[Seat];
        bool canWin = verifier.Verify(localState, player, SkillId.SelfDrawnWith13Orphans, null, null)
            || verifier.Verify(localState, player, SkillId.SelfDrawnWith7Pairs, null, null)
            || verifier.Verify(localState, player, SkillId.SelfDrawn, null, null);
        bool canKong = !localState.IsWallEmpty && verifier.Verify(localState, player, SkillId.Kong, null, null);

        if (canWin)
        {
            AllowedVerbs winAllowed = AllowedVerbs.Win | AllowedVerbs.Pass;
            if (canKong)
            {
                winAllowed |= AllowedVerbs.Kong;
            }

            LegacyRequestView winRequest = new(
                context.DecisionId,
                Seat,
                RequestKind.Win,
                winAllowed,
                context.StartTick,
                context.DeadlineTick,
                TargetTile: null);

            GameCommand? winDecision = Policy!(winRequest);
            if (winDecision is null)
            {
                return null;
            }

            if (winDecision.Value.Verb is CommandVerb.Win or CommandVerb.Kong)
            {
                return winDecision.Value;
            }
        }

        AllowedVerbs discardAllowed = AllowedVerbs.Discard;
        if (canKong)
        {
            discardAllowed |= AllowedVerbs.Kong;
        }

        LegacyRequestView discardRequest = new(
            context.DecisionId,
            Seat,
            RequestKind.Discard,
            discardAllowed,
            context.StartTick,
            context.DeadlineTick,
            TargetTile: null);
        return Policy!(discardRequest);
    }

    private GameCommand? BridgeDiscardResponse(in DecisionContext context, GameState localState, ICardAndSkillVerifier verifier)
    {
        if (context.TargetTile is not Tile target)
        {
            return null;
        }

        PlayerState player = localState.Players[Seat];
        AllowedVerbs allowed = AllowedVerbs.Pass;
        if (verifier.Verify(localState, player, SkillId.Pong, null, target))
        {
            allowed |= AllowedVerbs.Pong;
        }

        if (verifier.Verify(localState, player, SkillId.Kong, null, target))
        {
            allowed |= AllowedVerbs.Kong;
        }

        LegacyRequestView request = new(
            context.DecisionId,
            Seat,
            RequestKind.Pong,
            allowed,
            context.StartTick,
            context.DeadlineTick,
            target);
        return Policy!(request);
    }

    private GameCommand? BridgeRobbingKong(in DecisionContext context)
    {
        LegacyRequestView request = new(
            context.DecisionId,
            Seat,
            RequestKind.RobbingKong,
            AllowedVerbs.Win | AllowedVerbs.Pass,
            context.StartTick,
            context.DeadlineTick,
            context.TargetTile);
        return Policy!(request);
    }
}

/// <summary>测试用表现回调记录器，记录所有 <see cref="IPresentationSink"/> 调用供断言。</summary>
public sealed class RecordingPresentationSink : IPresentationSink
{
    public List<(byte RoundNo, byte BankerSeat, ushort WallCount, byte DealerStreak)> RoundsStarted { get; } = [];

    public List<(byte Seat, Tile[] Tiles)> Dealt { get; } = [];

    public List<(byte Seat, long DeadlineTick)> TurnsStarted { get; } = [];

    public List<(byte Seat, Tile Tile, ushort WallCount)> Drew { get; } = [];

    public List<(byte Seat, int Slot, Tile Tile)> Discarded { get; } = [];

    public List<(byte Seat, MeldKind Kind, Tile[] Tiles, byte TargetSeat)> Melds { get; } = [];

    public List<(byte Seat, Tile Tile)> SupplementKongsDeclared { get; } = [];

    public List<(byte HorseSeat, Tile Tile)> HorsesRevealed { get; } = [];

    public List<(byte Seat, Tile[] Tiles)> TilesRevealed { get; } = [];

    public List<RoundResult> RoundsEnded { get; } = [];

    public List<(short[] TotalScores, byte[] Ranking, string ReplayId)> GamesEnded { get; } = [];

    public List<(byte Seat, SeatState State)> SeatStatesChanged { get; } = [];

    public void OnRoundStarted(byte roundNo, byte bankerSeat, ushort wallCount, byte dealerStreak) =>
        RoundsStarted.Add((roundNo, bankerSeat, wallCount, dealerStreak));

    public void OnDealt(byte seat, IReadOnlyList<Tile> tiles) =>
        Dealt.Add((seat, [.. tiles]));

    public void OnTurnStarted(byte seat, long deadlineTick) =>
        TurnsStarted.Add((seat, deadlineTick));

    public void OnDrew(byte seat, Tile tile, ushort wallCount) =>
        Drew.Add((seat, tile, wallCount));

    public void OnDiscarded(byte seat, int slot, Tile tile) =>
        Discarded.Add((seat, slot, tile));

    public void OnMeld(byte seat, MeldKind kind, IReadOnlyList<Tile> tiles, byte targetSeat) =>
        Melds.Add((seat, kind, [.. tiles], targetSeat));

    public void OnHorseRevealed(byte horseSeat, Tile tile) =>
        HorsesRevealed.Add((horseSeat, tile));

    public void OnTilesRevealed(byte seat, IReadOnlyList<Tile> tiles) =>
        TilesRevealed.Add((seat, [.. tiles]));

    public void OnRoundEnded(RoundResult result) =>
        RoundsEnded.Add(result);

    public void OnGameEnded(IReadOnlyList<short> totalScores, IReadOnlyList<byte> ranking, string replayId) =>
        GamesEnded.Add(([.. totalScores], [.. ranking], replayId));

    public void OnSeatStateChanged(byte seat, SeatState state) =>
        SeatStatesChanged.Add((seat, state));

    public void OnSupplementKongDeclared(byte seat, Tile tile) =>
        SupplementKongsDeclared.Add((seat, tile));
}
