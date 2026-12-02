using Mahjong.Core.Content;
using Mahjong.Core.Flow;
using Mahjong.Core.Rules;
using Mahjong.Session.Sync;

namespace Mahjong.Session;

/// <summary>
/// 同构流程会话（D25）：以非阻塞 <see cref="ActionScheduler"/> 协程、成对 <see cref="ISyncChannel"/> API、
/// 每座独立 <see cref="IPlayerProxy"/> 与 <see cref="IPresentationSink"/> 驱动完整 8 局规则。
/// 不读墙钟、零线程阻塞、零反射、无静态可变状态，实例之间零共享。
/// </summary>
/// <remarks>
/// 生命周期：构造后未启动；<see cref="Start"/> 只能调用一次；<see cref="Step"/> 必须严格递增 tick。
/// 本类型不产生任何 <c>RequestOpened</c>/<c>RequestClosed</c> 事件；所有状态同步唯一经由 <see cref="ISyncChannel"/>。
/// </remarks>
public sealed partial class IsomorphicGameSession
{
    private readonly SessionConfig _config;
    private readonly IWinChecker _wins;
    private readonly IRandomSource _rng;
    private readonly ISyncChannel _channel;
    private readonly SyncStreamHub? _streamHub;
    private readonly IPresentationSink _presentation;
    private readonly TileType _joker;
    private readonly bool _jokerActive;
    private readonly IReadOnlyList<int> _dealerStreakBonus;
    private readonly int _followingBanker;
    private readonly int _horseBonus;
    private readonly bool _robbingKong;
    private readonly bool _kongFlowerContract;
    private readonly bool _twelveCardsContract;

    private readonly GameState _state = new();
    private readonly ScoreManager _scores = new();
    private readonly CardAndSkillVerifier _verifier;
    private readonly PongSkill _pongSkill;
    private readonly KongSkill _kongSkill;
    private readonly ActionScheduler _scheduler;
    private readonly IPlayerProxy[] _originalProxies = new IPlayerProxy[GameState.PlayerCount];
    private readonly IPlayerProxy[] _activeProxies = new IPlayerProxy[GameState.PlayerCount];
    private readonly BotPlayerProxy[] _fallbackBots = new BotPlayerProxy[GameState.PlayerCount];
    private readonly List<RoundResult> _roundResults = [];
    private readonly string _replayId;

    private long _tick;
    private long _currentStepTick;
    private long _decisionId;
    private bool _started;
    private bool _gameOver;
    private DrawSource _lastDrawSource;
    private ActiveDecisionState? _activeDecision;

    /// <summary>
    /// 构造同构权威会话：校验配置、通道与四座代理，装配规则校验器与托管 Bot 代理；不启动。
    /// </summary>
    /// <param name="config">会话配置。</param>
    /// <param name="content">只读内容目录（取鬼牌与规则变体）。</param>
    /// <param name="wins">只读胡牌判定器。</param>
    /// <param name="rng">权威随机源（仅用于首局起庄与洗牌）。</param>
    /// <param name="channel">同步通道（T-3a 仅支持权威通道）。</param>
    /// <param name="proxies">长度为 4 的逐座玩家代理，下标必须与 <see cref="IPlayerProxy.Seat"/> 一致。</param>
    /// <param name="presentation">可选纯表现输出接收器；为 null 时使用 <see cref="NullPresentationSink.Instance"/>。</param>
    /// <param name="streamHub">可选六流同步中枢引用（供外部通过 <see cref="StreamHub"/> 读取同步流）。</param>
    /// <param name="replayId">回放标识；不录制时为空串。</param>
    public IsomorphicGameSession(
        SessionConfig config,
        ContentCatalog content,
        IWinChecker wins,
        IRandomSource rng,
        ISyncChannel channel,
        IReadOnlyList<IPlayerProxy> proxies,
        IPresentationSink? presentation = null,
        SyncStreamHub? streamHub = null,
        string replayId = "")
    {
        ArgumentNullException.ThrowIfNull(config);
        ArgumentNullException.ThrowIfNull(content);
        ArgumentNullException.ThrowIfNull(wins);
        ArgumentNullException.ThrowIfNull(channel);
        ArgumentNullException.ThrowIfNull(proxies);
        ArgumentNullException.ThrowIfNull(replayId);

        if (!channel.IsAuthority)
        {
            throw new NotSupportedException("镜像模式通道将在 M2.6 T-3b 实现，当前仅支持权威通道。");
        }

        ArgumentNullException.ThrowIfNull(rng);

        bool[] humanSeats = ValidateConfig(config);
        ValidateProxies(proxies);

        _config = config;
        _humanSeats = humanSeats;
        Seats = Array.AsReadOnly(_seatStates);
        InitializeSeats();

        _wins = wins;
        _rng = rng;
        _channel = channel;
        _streamHub = streamHub;
        _presentation = presentation ?? NullPresentationSink.Instance;
        _replayId = replayId;

        _joker = content.Joker.Mode == JokerMode.FixedType && content.Joker.Type.HasValue
            ? content.Joker.Type.GetValueOrDefault()
            : default;
        _jokerActive = IsJokerActive(_joker);
        _dealerStreakBonus = content.Variants.DealerStreakBonus;
        _followingBanker = content.Variants.FollowingBanker;
        _horseBonus = content.Variants.HorseBonus;
        _robbingKong = content.Variants.RobbingKong;
        _kongFlowerContract = content.Variants.KongFlowerContract;
        _twelveCardsContract = content.Variants.TwelveCardsContract;

        _verifier = new CardAndSkillVerifier(wins, _joker);
        _pongSkill = new PongSkill(_joker);
        _kongSkill = new KongSkill(_joker);
        _scheduler = new ActionScheduler(NullRequestRegistry.Instance);

        for (byte seat = 0; seat < GameState.PlayerCount; seat++)
        {
            _originalProxies[seat] = proxies[seat];
            _activeProxies[seat] = proxies[seat];
            _fallbackBots[seat] = new BotPlayerProxy(
                seat,
                _wins,
                _verifier,
                _config.TickRate,
                () => _currentStepTick,
                _joker);
        }

        RoundResults = _roundResults.AsReadOnly();
    }

    /// <summary>当前局面状态；会话存活期间恒为同一实例。</summary>
    public GameState State => _state;

    /// <summary>最近一次成功 <see cref="Step"/> 的逻辑 tick；首次 Step 前为 0。</summary>
    public long Tick => _tick;

    /// <summary>当前正在推进或最近一次推进的逻辑 tick（供同构代理查询，不读墙钟）。</summary>
    internal long CurrentStepTick => _currentStepTick;

    /// <summary>是否已调用 <see cref="Start"/>。</summary>
    public bool IsStarted => _started;

    /// <summary>8 局是否已全部结束。</summary>
    public bool IsGameOver => _gameOver;

    /// <summary>当前会话是否运行在权威模式。</summary>
    public bool IsAuthority => _channel.IsAuthority;

    /// <summary>最近分配的同构决策点编号；尚未进入决策点时为 0。</summary>
    public long CurrentDecisionId => _decisionId;

    /// <summary>当前尚未裁决的决策上下文；无活跃决策时为 null。</summary>
    public DecisionContext? ActiveDecision => _activeDecision?.Context;

    /// <summary>本会话绑定的同步通道。</summary>
    public ISyncChannel Channel => _channel;

    /// <summary>可选六流同步中枢引用。</summary>
    public SyncStreamHub? StreamHub => _streamHub;

    /// <summary>回放标识。</summary>
    public string ReplayId => _replayId;

    /// <summary>只读动作校验器。</summary>
    public ICardAndSkillVerifier Verifier => _verifier;

    /// <summary>已完成的各局结算快照（按局序）。</summary>
    public IReadOnlyList<RoundResult> RoundResults { get; }

    /// <summary>获取指定座位当前生效的代理实例。</summary>
    public IPlayerProxy GetActiveProxy(byte seat)
    {
        RequireSeat(seat);
        return _activeProxies[seat];
    }

    /// <summary>
    /// 启动会话：向通道与表现层发布四座初始状态，创建单根动作协程并交给调度器。
    /// 重复调用抛异常。
    /// </summary>
    public void Start()
    {
        if (_started)
        {
            throw new InvalidOperationException("会话已启动，Start 只能调用一次。");
        }

        _started = true;
        for (byte seat = 0; seat < GameState.PlayerCount; seat++)
        {
            SeatState state = _seatStates[seat].State;
            _channel.PublishSeatState(seat, state);
            _presentation.OnSeatStateChanged(seat, state);
        }

        GameAction loop = _scheduler.CreateAction("IsomorphicGameLoop", RunGameLoop(), priority: 10, interruptible: false);
        _scheduler.Start(loop);
    }

    /// <summary>
    /// 推进一个逻辑 tick：更新权威通道 tick，扫描断线宽限到期，再推进同构协程。
    /// </summary>
    /// <param name="tick">严格递增的逻辑 tick。</param>
    public void Step(long tick)
    {
        if (!_started)
        {
            throw new InvalidOperationException("会话尚未启动，不能 Step。");
        }

        if (tick <= _tick)
        {
            throw new ArgumentOutOfRangeException(nameof(tick), tick, "Step 的 tick 必须严格递增。");
        }

        _currentStepTick = tick;

        if (_gameOver)
        {
            _tick = tick;
            return;
        }

        if (_channel is AuthoritySyncChannel authorityChannel)
        {
            authorityChannel.SetAuthorityTick(tick);
        }

        ScanGraceDeadlines(tick);
        _scheduler.Step(tick);
        _tick = tick;
    }

    private static void ValidateProxies(IReadOnlyList<IPlayerProxy> proxies)
    {
        if (proxies.Count != GameState.PlayerCount)
        {
            throw new ArgumentException($"必须提供恰好 {GameState.PlayerCount} 个座位代理。", nameof(proxies));
        }

        for (byte seat = 0; seat < GameState.PlayerCount; seat++)
        {
            IPlayerProxy proxy = proxies[seat]
                ?? throw new ArgumentNullException(nameof(proxies), $"座位 {seat} 的代理不得为 null。");
            if (proxy.Seat != seat)
            {
                throw new ArgumentException(
                    $"下标 {seat} 的代理绑定了错误座位 {proxy.Seat}。",
                    nameof(proxies));
            }
        }
    }

    private static bool[] ValidateConfig(SessionConfig config)
    {
        bool[] humanSeats = ResolveHumanSeats(config);
        int humanCount = 0;
        foreach (bool human in humanSeats)
        {
            if (human)
            {
                humanCount++;
            }
        }

        int expectedBotCount = GameState.PlayerCount - humanCount;
        if (config.BotCount != expectedBotCount)
        {
            throw new ArgumentException($"Bot 数必须为 {expectedBotCount}。", "config");
        }

        if (config.TickRate < 1)
        {
            throw new ArgumentOutOfRangeException("config", config.TickRate, "TickRate 至少为 1。");
        }

        if (config.TurnTimeoutTicks < 1)
        {
            throw new ArgumentOutOfRangeException("config", config.TurnTimeoutTicks, "TurnTimeoutTicks 至少为 1。");
        }

        if (config.ResponseTimeoutTicks < 1)
        {
            throw new ArgumentOutOfRangeException("config", config.ResponseTimeoutTicks, "ResponseTimeoutTicks 至少为 1。");
        }

        if (config.GraceTicks < 1)
        {
            throw new ArgumentOutOfRangeException("config", config.GraceTicks, "GraceTicks 至少为 1。");
        }

        return humanSeats;
    }

    private static bool[] ResolveHumanSeats(SessionConfig config)
    {
        bool[] humanSeats = new bool[GameState.PlayerCount];
        if (config.HumanSeats is null)
        {
            if (config.HumanSeat is byte single)
            {
                RequireSeatInConfig(single);
                humanSeats[single] = true;
            }

            return humanSeats;
        }

        foreach (byte seat in config.HumanSeats)
        {
            RequireSeatInConfig(seat);
            humanSeats[seat] = true;
        }

        if (config.HumanSeat is byte declared
            && (config.HumanSeats.Count != 1 || !config.HumanSeats.Contains(declared)))
        {
            throw new ArgumentException("HumanSeats 必须恰为 { HumanSeat }，或把 HumanSeat 置空。", "config");
        }

        return humanSeats;
    }

    private static void RequireSeatInConfig(byte seat)
    {
        if (seat >= GameState.PlayerCount)
        {
            throw new ArgumentOutOfRangeException("config", seat, "真人座位必须在 0–3。");
        }
    }

    private static bool IsJokerActive(TileType joker) =>
        (byte)joker.Suit >= (byte)SuitType.Character && (byte)joker.Suit <= (byte)SuitType.Dragon;

    private static short[] CopyScores(IReadOnlyList<short> source)
    {
        short[] copy = new short[source.Count];
        for (int index = 0; index < copy.Length; index++)
        {
            copy[index] = source[index];
        }

        return copy;
    }

    /// <summary>本回合最近一次摸牌来源，仅用于杠上开花位与承包判定。</summary>
    private enum DrawSource : byte
    {
        Normal = 0,
        KongExposed = 1,
        KongConcealed = 2,
        KongSupplement = 3,
    }

    /// <summary>空请求注册表：同构流程不使用 WaitRequest。</summary>
    private sealed class NullRequestRegistry : IRequestRegistry
    {
        public static NullRequestRegistry Instance { get; } = new();

        public void BeginTick(long tick)
        {
        }

        public bool TryConsume(long requestId, out RequestOutcome outcome)
        {
            outcome = default;
            return false;
        }
    }
}
