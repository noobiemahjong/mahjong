using Mahjong.Core.Bot;
using Mahjong.Core.Flow;
using Mahjong.Core.Rules;

namespace Mahjong.Session.Sync;

/// <summary>
/// 本端真人座位代理：在 <see cref="BeginDecision"/> 中使用 <see cref="ICardAndSkillVerifier"/> 本地预校验合法动作；
/// 响应窗口（<see cref="DecisionKind.DiscardResponse"/> / <see cref="DecisionKind.RobbingKongResponse"/>）
/// 无合法动作时不弹 UI、也不产生冗余 <see cref="CommandVerb.Pass"/> 提交（与服务端隐式自动 Pass 配合）。
/// </summary>
public sealed class LocalUiPlayerProxy : IPlayerProxy
{
    private readonly Func<PlayerState, Tile, bool>? _canRobbingKongWin;
    private long _clientSeq;
    private bool _hasPendingSubmission;
    private GameCommand _pendingSubmission;

    /// <summary>构造本端真人座位代理。</summary>
    /// <param name="seat">绑定的固定座位 0–3。</param>
    /// <param name="canRobbingKongWin">可选抢杠胡判定器（与服务端同口径）；为 null 时抢杠窗口视为不可抢胡。</param>
    public LocalUiPlayerProxy(byte seat, Func<PlayerState, Tile, bool>? canRobbingKongWin = null)
    {
        RequireSeat(seat);
        Seat = seat;
        _canRobbingKongWin = canRobbingKongWin;
    }

    /// <summary>构造使用 <see cref="IWinChecker"/> 与鬼牌判定抢杠胡的本端真人座位代理。</summary>
    public LocalUiPlayerProxy(byte seat, IWinChecker wins, TileType joker = default)
        : this(seat, CreateRobbingKongPredicate(wins, joker))
    {
    }

    /// <inheritdoc />
    public byte Seat { get; }

    /// <summary>当前是否处于弹出交互提示状态。</summary>
    public bool IsPromptOpen { get; private set; }

    /// <summary>当前打开的决策上下文；未弹 UI 时为 <c>null</c>。</summary>
    public DecisionContext? ActiveDecision { get; private set; }

    /// <summary>当前打开提示的本地合法动词位集；未弹 UI 时为 <see cref="AllowedVerbs.None"/>。</summary>
    public AllowedVerbs AvailableVerbs { get; private set; }

    /// <summary>仅在存在至少一个合法动作时触发；无合法响应时不触发。</summary>
    public event Action<DecisionContext, AllowedVerbs>? PromptOpened;

    /// <summary>决策点结束且之前曾打开提示时触发。</summary>
    public event Action<long>? PromptClosed;

    /// <inheritdoc />
    public void BeginDecision(in DecisionContext context, GameState localState, ICardAndSkillVerifier verifier)
    {
        ArgumentNullException.ThrowIfNull(localState);
        ArgumentNullException.ThrowIfNull(verifier);

        CloseActivePromptIfNeeded();
        _hasPendingSubmission = false;

        AllowedVerbs legal = ComputeLegalVerbs(in context, localState, verifier);
        if (legal == AllowedVerbs.None)
        {
            return;
        }

        IsPromptOpen = true;
        ActiveDecision = context;
        AvailableVerbs = legal;
        PromptOpened?.Invoke(context, legal);
    }

    /// <summary>
    /// 由 UI 提交本座玩家操作；仅当对应决策点已打开提示、动词在 <see cref="AvailableVerbs"/> 内且尚未提交时接受。
    /// </summary>
    public bool SubmitFromUi(long decisionId, CommandVerb verb, int slot = 0, ushort cardId = 0)
    {
        if (!IsPromptOpen || ActiveDecision is not DecisionContext active || active.DecisionId != decisionId)
        {
            return false;
        }

        if (_hasPendingSubmission || !IsVerbAllowed(AvailableVerbs, verb))
        {
            return false;
        }

        _pendingSubmission = new GameCommand(++_clientSeq, 0, Seat, verb, slot, cardId, decisionId);
        _hasPendingSubmission = true;
        return true;
    }

    /// <inheritdoc />
    public bool TryPollSubmission(long decisionId, out GameCommand command)
    {
        if (_hasPendingSubmission && _pendingSubmission.RequestId == decisionId)
        {
            command = _pendingSubmission;
            _hasPendingSubmission = false;
            return true;
        }

        command = default;
        return false;
    }

    /// <inheritdoc />
    public void EndDecision(long decisionId)
    {
        if (ActiveDecision is DecisionContext active && active.DecisionId == decisionId)
        {
            _hasPendingSubmission = false;
            CloseActivePromptIfNeeded();
        }
    }

    private void CloseActivePromptIfNeeded()
    {
        if (!IsPromptOpen || ActiveDecision is not DecisionContext active)
        {
            return;
        }

        long closedId = active.DecisionId;
        IsPromptOpen = false;
        ActiveDecision = null;
        AvailableVerbs = AllowedVerbs.None;
        PromptClosed?.Invoke(closedId);
    }

    private AllowedVerbs ComputeLegalVerbs(in DecisionContext context, GameState localState, ICardAndSkillVerifier verifier)
    {
        PlayerState player = localState.Players[Seat];
        return context.Kind switch
        {
            DecisionKind.TurnAction => ComputeTurnActionVerbs(in context, localState, player, verifier),
            DecisionKind.DiscardResponse => ComputeDiscardResponseVerbs(in context, localState, player, verifier),
            DecisionKind.RobbingKongResponse => ComputeRobbingKongVerbs(in context, localState, player),
            DecisionKind.RoundContinue => AllowedVerbs.Pass,
            _ => AllowedVerbs.None,
        };
    }

    private AllowedVerbs ComputeTurnActionVerbs(
        in DecisionContext context,
        GameState localState,
        PlayerState player,
        ICardAndSkillVerifier verifier)
    {
        if (localState.CurrentSeat != Seat)
        {
            return AllowedVerbs.None;
        }

        AllowedVerbs verbs = AllowedVerbs.None;
        if (context.AllowWinAndKong)
        {
            if (verifier.Verify(localState, player, SkillId.SelfDrawnWith13Orphans, null, null)
                || verifier.Verify(localState, player, SkillId.SelfDrawnWith7Pairs, null, null)
                || verifier.Verify(localState, player, SkillId.SelfDrawn, null, null))
            {
                verbs |= AllowedVerbs.Win;
            }

            if (verifier.Verify(localState, player, SkillId.Kong, null, null))
            {
                verbs |= AllowedVerbs.Kong;
            }
        }

        IReadOnlyList<Tile> hand = player.Hand.Items;
        for (int slot = 0; slot < hand.Count; slot++)
        {
            if (verifier.Verify(localState, player, null, hand[slot], null))
            {
                verbs |= AllowedVerbs.Discard;
                break;
            }
        }

        return verbs;
    }

    private AllowedVerbs ComputeDiscardResponseVerbs(
        in DecisionContext context,
        GameState localState,
        PlayerState player,
        ICardAndSkillVerifier verifier)
    {
        if (localState.CurrentSeat == Seat || context.TargetTile is not Tile target)
        {
            return AllowedVerbs.None;
        }

        AllowedVerbs verbs = AllowedVerbs.None;
        if (verifier.Verify(localState, player, SkillId.Pong, null, target))
        {
            verbs |= AllowedVerbs.Pong;
        }

        if (verifier.Verify(localState, player, SkillId.Kong, null, target))
        {
            verbs |= AllowedVerbs.Kong;
        }

        return verbs == AllowedVerbs.None ? AllowedVerbs.None : verbs | AllowedVerbs.Pass;
    }

    private AllowedVerbs ComputeRobbingKongVerbs(in DecisionContext context, GameState localState, PlayerState player)
    {
        if (localState.CurrentSeat == Seat || context.TargetTile is not Tile fourthTile)
        {
            return AllowedVerbs.None;
        }

        return _canRobbingKongWin is not null && _canRobbingKongWin(player, fourthTile)
            ? AllowedVerbs.Win | AllowedVerbs.Pass
            : AllowedVerbs.None;
    }

    private static bool IsVerbAllowed(AllowedVerbs allowed, CommandVerb verb) => verb switch
    {
        CommandVerb.Discard => (allowed & AllowedVerbs.Discard) != 0,
        CommandVerb.Pong => (allowed & AllowedVerbs.Pong) != 0,
        CommandVerb.Kong => (allowed & AllowedVerbs.Kong) != 0,
        CommandVerb.Win => (allowed & AllowedVerbs.Win) != 0,
        CommandVerb.Pass => (allowed & AllowedVerbs.Pass) != 0,
        _ => false,
    };

    /// <summary>构造动态读取鬼牌牌种的抢杠胡判定谓词。</summary>
    public static Func<PlayerState, Tile, bool> CreateRobbingKongPredicate(IWinChecker wins, TileType joker) =>
        CreateRobbingKongPredicate(wins, () => joker);

    /// <summary>构造每局动态读取鬼牌牌种的抢杠胡判定谓词（兼容翻鬼模式）。</summary>
    public static Func<PlayerState, Tile, bool> CreateRobbingKongPredicate(IWinChecker wins, Func<TileType> jokerProvider)
    {
        ArgumentNullException.ThrowIfNull(wins);
        ArgumentNullException.ThrowIfNull(jokerProvider);
        return (player, fourthTile) =>
        {
            TileType joker = jokerProvider();
            IReadOnlyList<Tile> hand = player.Hand.Items;
            Tile[] combined = new Tile[hand.Count + 1];
            for (int index = 0; index < hand.Count; index++)
            {
                combined[index] = hand[index];
            }

            combined[hand.Count] = fourthTile;
            return wins.IsThirteenOrphans(combined, joker)
                || wins.IsSevenPairs(combined, joker)
                || wins.IsWin(combined, player.Melds, joker);
        };
    }

    private static void RequireSeat(byte seat)
    {
        if (seat >= GameState.PlayerCount)
        {
            throw new ArgumentOutOfRangeException(nameof(seat), seat, "座位必须在 0–3。");
        }
    }
}

/// <summary>
/// Bot 玩家代理：复用 <see cref="SimpleBotPolicy"/>（或任意 <see cref="IBotPolicy"/>），
/// 按 <c>max(1, ceil(TickRate * 1000 / 1000))</c> tick（10Hz = 10 tick）延迟产出确定性命令。
/// 不读墙钟、不消费随机源。
/// </summary>
public sealed class BotPlayerProxy : IPlayerProxy
{
    private static readonly SkillId[] TurnSkills = [SkillId.SelfDrawn, SkillId.SelfDrawnWith7Pairs, SkillId.SelfDrawnWith13Orphans, SkillId.Kong];
    private static readonly SkillId[] ResponseSkills = [SkillId.Pong, SkillId.Kong];
    private static readonly IRandomSource ForbiddenRandom = new ForbiddenRandomSource();

    private readonly IBotPolicy _policy;
    private readonly Func<long> _currentTickProvider;
    private readonly Func<PlayerState, Tile, bool>? _canRobbingKongWin;
    private bool _hasPending;
    private long _dueTick;
    private GameCommand _pendingCommand;

    /// <summary>构造使用自定义策略的 Bot 代理。</summary>
    /// <param name="seat">绑定的固定座位 0–3。</param>
    /// <param name="policy">决策策略（默认复用 <see cref="SimpleBotPolicy"/>）。</param>
    /// <param name="tickRate">逻辑 tick 频率（Hz），用于计算延迟 tick。</param>
    /// <param name="currentTickProvider">返回当前逻辑 tick 的委托；不得读取系统墙钟。</param>
    /// <param name="canRobbingKongWin">可选抢杠胡判定器。</param>
    public BotPlayerProxy(
        byte seat,
        IBotPolicy policy,
        int tickRate,
        Func<long> currentTickProvider,
        Func<PlayerState, Tile, bool>? canRobbingKongWin = null)
    {
        if (seat >= GameState.PlayerCount)
        {
            throw new ArgumentOutOfRangeException(nameof(seat), seat, "座位必须在 0–3。");
        }

        ArgumentNullException.ThrowIfNull(policy);
        if (tickRate < 1)
        {
            throw new ArgumentOutOfRangeException(nameof(tickRate), tickRate, "TickRate 必须至少为 1。");
        }

        ArgumentNullException.ThrowIfNull(currentTickProvider);

        Seat = seat;
        _policy = policy;
        DelayTicks = ComputeDelayTicks(tickRate);
        _currentTickProvider = currentTickProvider;
        _canRobbingKongWin = canRobbingKongWin;
    }

    /// <summary>构造复用 <see cref="SimpleBotPolicy"/> 的 Bot 代理。</summary>
    public BotPlayerProxy(
        byte seat,
        IWinChecker wins,
        ICardAndSkillVerifier verifier,
        int tickRate,
        Func<long> currentTickProvider,
        TileType joker = default)
        : this(
            seat,
            new SimpleBotPolicy(wins, verifier),
            tickRate,
            currentTickProvider,
            LocalUiPlayerProxy.CreateRobbingKongPredicate(wins, joker))
    {
    }

    /// <inheritdoc />
    public byte Seat { get; }

    /// <summary>Bot 应答延迟（tick）：<c>max(1, ceil(TickRate * 1000 / 1000))</c>，10Hz 下为 10。</summary>
    public int DelayTicks { get; }

    /// <summary>计算指定 tick 率下的 Bot 应答延迟 tick 数。</summary>
    public static int ComputeDelayTicks(int tickRate)
    {
        if (tickRate < 1)
        {
            throw new ArgumentOutOfRangeException(nameof(tickRate), tickRate, "TickRate 必须至少为 1。");
        }

        long delay = (((long)tickRate * 1000) + 999) / 1000;
        if (delay < 1)
        {
            delay = 1;
        }

        return delay > int.MaxValue ? int.MaxValue : (int)delay;
    }

    /// <inheritdoc />
    public void BeginDecision(in DecisionContext context, GameState localState, ICardAndSkillVerifier verifier)
    {
        ArgumentNullException.ThrowIfNull(localState);
        ArgumentNullException.ThrowIfNull(verifier);

        _hasPending = false;
        PlayerState player = localState.Players[Seat];

        if (context.Kind == DecisionKind.RoundContinue)
        {
            _pendingCommand = new GameCommand(0, 0, Seat, CommandVerb.Pass, 0, 0, context.DecisionId);
            _dueTick = context.StartTick;
            _hasPending = true;
            return;
        }

        if (context.Kind == DecisionKind.TurnAction)
        {
            if (localState.CurrentSeat != Seat)
            {
                return;
            }

            var botContext = new BotContext(
                localState,
                player,
                context.AllowWinAndKong ? TurnSkills : Array.Empty<SkillId>(),
                ForbiddenRandom);
            BotDecision decision = _policy.Decide(botContext);
            _pendingCommand = ConvertDecision(player, context.DecisionId, decision);
            _dueTick = context.StartTick + DelayTicks;
            _hasPending = true;
            return;
        }

        if (localState.CurrentSeat == Seat)
        {
            return;
        }

        if (context.Kind == DecisionKind.DiscardResponse)
        {
            if (context.TargetTile is not Tile target)
            {
                return;
            }

            var botContext = new BotContext(localState, player, ResponseSkills, ForbiddenRandom, targetCard: target);
            BotDecision decision = _policy.Decide(botContext);
            _pendingCommand = ConvertDecision(player, context.DecisionId, decision);
            _dueTick = context.StartTick + DelayTicks;
            _hasPending = true;
            return;
        }

        if (context.Kind == DecisionKind.RobbingKongResponse && context.TargetTile is Tile fourthTile)
        {
            CommandVerb verb = _canRobbingKongWin is not null && _canRobbingKongWin(player, fourthTile)
                ? CommandVerb.Win
                : CommandVerb.Pass;
            _pendingCommand = new GameCommand(0, 0, Seat, verb, 0, 0, context.DecisionId);
            _dueTick = context.StartTick + DelayTicks;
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

    private GameCommand ConvertDecision(PlayerState player, long decisionId, BotDecision decision)
    {
        if (decision.Skill is SkillId skill)
        {
            if (decision.Card is not null)
            {
                throw new InvalidOperationException("Bot 决策同时给出技能与出牌。");
            }

            CommandVerb verb = skill switch
            {
                SkillId.Pong => CommandVerb.Pong,
                SkillId.Kong => CommandVerb.Kong,
                SkillId.SelfDrawn or SkillId.SelfDrawnWith7Pairs or SkillId.SelfDrawnWith13Orphans => CommandVerb.Win,
                _ => throw new InvalidOperationException($"Bot 选择了不支持的技能 {skill}。"),
            };
            return new GameCommand(0, 0, Seat, verb, 0, 0, decisionId);
        }

        if (decision.Card is Tile card)
        {
            int slot = player.Hand.IndexOf(card);
            if (slot < 0)
            {
                throw new InvalidOperationException("Bot 选择了不在手中的牌。");
            }

            return new GameCommand(0, 0, Seat, CommandVerb.Discard, slot, card.Id, decisionId);
        }

        return new GameCommand(0, 0, Seat, CommandVerb.Pass, 0, 0, decisionId);
    }

    /// <summary>禁止消费随机源的哨兵实现，保证 Bot 决策确定性。</summary>
    private sealed class ForbiddenRandomSource : IRandomSource
    {
        public uint NextUInt() =>
            throw new InvalidOperationException("BotPlayerProxy 不得消费随机源。");
    }
}

/// <summary>
/// 权威端远端真人座位代理：接收来自网络层的本座命令，并支持断线后切换至托管 <see cref="BotPlayerProxy"/> 及重连交还。
/// </summary>
public sealed class RemotePlayerProxy : IPlayerProxy
{
    private readonly BotPlayerProxy? _fallbackBot;
    private bool _hasActiveDecision;
    private DecisionContext _activeDecision;
    private GameState? _activeState;
    private ICardAndSkillVerifier? _activeVerifier;
    private bool _hasPendingRemote;
    private bool _acceptedForCurrentDecision;
    private GameCommand _pendingRemote;

    /// <summary>构造远端真人座位代理。</summary>
    /// <param name="seat">绑定的固定座位 0–3。</param>
    /// <param name="fallbackBot">可选托管 Bot 代理，其座位必须与 <paramref name="seat"/> 一致。</param>
    public RemotePlayerProxy(byte seat, BotPlayerProxy? fallbackBot = null)
    {
        if (seat >= GameState.PlayerCount)
        {
            throw new ArgumentOutOfRangeException(nameof(seat), seat, "座位必须在 0–3。");
        }

        if (fallbackBot is not null && fallbackBot.Seat != seat)
        {
            throw new ArgumentException(
                $"托管 Bot 座位 {fallbackBot.Seat} 与远端代理座位 {seat} 不一致。",
                nameof(fallbackBot));
        }

        Seat = seat;
        _fallbackBot = fallbackBot;
    }

    /// <inheritdoc />
    public byte Seat { get; }

    /// <summary>当前是否处于 Bot 托管状态。</summary>
    public bool IsBotControlled { get; private set; }

    /// <summary>
    /// 切换 Bot 托管状态：切入托管且存在活跃决策时立即委托给托管 Bot；交还真人时取消未到期的 Bot 决策。
    /// </summary>
    /// <param name="botControlled"><c>true</c> 切入托管，<c>false</c> 交还真人。</param>
    /// <param name="takeoverTick">切入托管时的逻辑 tick（可选；提供时以此作为托管 Bot 的起始 tick）。</param>
    public void SetBotControlled(bool botControlled, long? takeoverTick = null)
    {
        if (botControlled && _fallbackBot is null)
        {
            throw new InvalidOperationException("未配置托管 Bot，无法切换为托管状态。");
        }

        if (IsBotControlled == botControlled)
        {
            return;
        }

        IsBotControlled = botControlled;
        if (!_hasActiveDecision)
        {
            return;
        }

        if (botControlled)
        {
            _hasPendingRemote = false;
            DecisionContext context = takeoverTick is long tick
                ? _activeDecision with { StartTick = tick }
                : _activeDecision;
            _fallbackBot!.BeginDecision(in context, _activeState!, _activeVerifier!);
        }
        else
        {
            _fallbackBot?.EndDecision(_activeDecision.DecisionId);
        }
    }

    /// <summary>
    /// 投递一条来自网络层的远端命令：校验座位、当前活跃决策号与托管状态，并对同一决策点保持首次幂等。
    /// </summary>
    public bool EnqueueRemoteCommand(in GameCommand command)
    {
        if (IsBotControlled || !_hasActiveDecision)
        {
            return false;
        }

        if (command.Seat != Seat || command.RequestId != _activeDecision.DecisionId)
        {
            return false;
        }

        if (_acceptedForCurrentDecision)
        {
            return false;
        }

        _pendingRemote = command;
        _hasPendingRemote = true;
        _acceptedForCurrentDecision = true;
        return true;
    }

    /// <inheritdoc />
    public void BeginDecision(in DecisionContext context, GameState localState, ICardAndSkillVerifier verifier)
    {
        ArgumentNullException.ThrowIfNull(localState);
        ArgumentNullException.ThrowIfNull(verifier);

        _hasActiveDecision = true;
        _activeDecision = context;
        _activeState = localState;
        _activeVerifier = verifier;
        _hasPendingRemote = false;
        _acceptedForCurrentDecision = false;

        if (IsBotControlled)
        {
            _fallbackBot!.BeginDecision(in context, localState, verifier);
        }
    }

    /// <inheritdoc />
    public bool TryPollSubmission(long decisionId, out GameCommand command)
    {
        if (!_hasActiveDecision || _activeDecision.DecisionId != decisionId)
        {
            command = default;
            return false;
        }

        if (IsBotControlled)
        {
            return _fallbackBot!.TryPollSubmission(decisionId, out command);
        }

        if (_hasPendingRemote)
        {
            command = _pendingRemote;
            _hasPendingRemote = false;
            return true;
        }

        command = default;
        return false;
    }

    /// <inheritdoc />
    public void EndDecision(long decisionId)
    {
        if (!_hasActiveDecision || _activeDecision.DecisionId != decisionId)
        {
            return;
        }

        _hasActiveDecision = false;
        _activeState = null;
        _activeVerifier = null;
        _hasPendingRemote = false;
        _acceptedForCurrentDecision = false;
        _fallbackBot?.EndDecision(decisionId);
    }
}

/// <summary>
/// 空操作玩家代理：用于观战端全部座位以及镜像端的非本座，永不产生命令提交。
/// </summary>
public sealed class SpectatorNullProxy : IPlayerProxy
{
    /// <summary>构造绑定指定座位的空操作代理。</summary>
    public SpectatorNullProxy(byte seat)
    {
        if (seat >= GameState.PlayerCount)
        {
            throw new ArgumentOutOfRangeException(nameof(seat), seat, "座位必须在 0–3。");
        }

        Seat = seat;
    }

    /// <inheritdoc />
    public byte Seat { get; }

    /// <inheritdoc />
    public void BeginDecision(in DecisionContext context, GameState localState, ICardAndSkillVerifier verifier)
    {
    }

    /// <inheritdoc />
    public bool TryPollSubmission(long decisionId, out GameCommand command)
    {
        command = default;
        return false;
    }

    /// <inheritdoc />
    public void EndDecision(long decisionId)
    {
    }
}
