using Mahjong.Core.Bot;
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
/// 本类型采用同构零询问镜像模型；所有状态同步唯一经由 <see cref="ISyncChannel"/>。
/// </remarks>
public sealed partial class GameSession
{
    private readonly SessionConfig _config;
    private readonly IWinChecker _wins;
    private readonly IRandomSource? _rng;
    private readonly ISyncChannel _channel;
    private readonly SyncStreamHub? _streamHub;
    private readonly IPresentationSink _presentation;
    private readonly ISyncRecorder? _recorder;
    private readonly IDecisionTraceRecorder? _traceRecorder;
    private readonly MatchRules _rules;
    private readonly ushort[] _deckTileIds;
    private TileType _joker;
    private bool _jokerActive;
    private Tile? _jokerIndicator;
    private readonly IReadOnlyList<int> _dealerStreakBonus;
    private readonly int _followingBanker;
    private readonly int _horseBonus;
    private readonly int _horseCount;
    private readonly bool _robbingKong;
    private readonly bool _kongFlowerContract;
    private readonly bool _twelveCardsContract;

    private readonly GameState _state = new();
    private readonly ScoreManager _scores = new();
    private CardAndSkillVerifier _verifier;
    private PongSkill _pongSkill;
    private KongSkill _kongSkill;
    private readonly ActionScheduler _scheduler;
    private readonly IPlayerProxy[] _originalProxies = new IPlayerProxy[GameState.PlayerCount];
    private readonly IPlayerProxy[] _activeProxies = new IPlayerProxy[GameState.PlayerCount];
    private readonly BotPlayerProxy?[] _fallbackBots = new BotPlayerProxy?[GameState.PlayerCount];
    private readonly List<RoundResult> _roundResults = [];
    private readonly string _replayId;
    private readonly ulong _replaySeed;
    private ulong _resolvedReplaySeed;

    private long _tick;
    private long _currentStepTick;
    private long _decisionId;
    private bool _started;
    private bool _gameOver;
    private DrawSource _lastDrawSource;
    private ActiveDecisionState? _activeDecision;

    /// <summary>局间结算等待态变更（权威端）：参数为 (pendingMask, readyMask)，全 0 表示等待结束。</summary>
    public event Action<byte, byte>? RoundContinueStateChanged;

    /// <summary>当前局间结算等待态掩码（权威端实时更新；非等待期为 (0, 0)）。</summary>
    public (byte PendingMask, byte ReadyMask) CurrentRoundContinueState { get; private set; }

    /// <summary>
    /// 构造同构会话（权威或镜像）：校验配置、通道、随机源硬约束与四座代理，装配规则校验器；不启动。
    /// 权威模式要求 <paramref name="rng"/> 非空；镜像模式强制要求 <paramref name="rng"/> 为 <c>null</c>。
    /// </summary>
    /// <param name="config">会话配置。</param>
    /// <param name="content">只读内容目录（取鬼牌与规则变体）。</param>
    /// <param name="wins">只读胡牌判定器。</param>
    /// <param name="rng">权威随机源（权威模式必填，镜像模式必须为 <c>null</c>）。</param>
    /// <param name="channel">同步通道（权威或镜像）。</param>
    /// <param name="proxies">长度为 4 的逐座玩家代理，下标必须与 <see cref="IPlayerProxy.Seat"/> 一致。</param>
    /// <param name="presentation">可选纯表现输出接收器；为 null 时使用 <see cref="NullPresentationSink.Instance"/>。</param>
    /// <param name="streamHub">可选六流同步中枢引用（供外部通过 <see cref="StreamHub"/> 读取同步流）。</param>
    /// <param name="replayId">回放标识；不录制时为空串。</param>
    /// <param name="traceRecorder">可选决策轨迹记录器；生产默认 <c>null</c> 零分配。</param>
    /// <param name="recorder">可选全景同步流录制器（仅权威模式挂接至 <paramref name="streamHub"/>）。</param>
    /// <param name="fallbackBotPolicy">可选托管 Bot 策略；未传入时使用 <see cref="SimpleBotPolicy"/>。</param>
    /// <param name="replaySeed">权威会话随机种子（仅终局经 <see cref="SyncTag.ReplaySeed"/> 公开下发）。</param>
    public GameSession(
        SessionConfig config,
        ContentCatalog content,
        IWinChecker wins,
        IRandomSource? rng,
        ISyncChannel channel,
        IReadOnlyList<IPlayerProxy> proxies,
        IPresentationSink? presentation = null,
        SyncStreamHub? streamHub = null,
        string replayId = "",
        IDecisionTraceRecorder? traceRecorder = null,
        ISyncRecorder? recorder = null,
        IBotPolicy? fallbackBotPolicy = null,
        ulong replaySeed = 0)
    {
        ArgumentNullException.ThrowIfNull(config);
        ArgumentNullException.ThrowIfNull(content);
        ArgumentNullException.ThrowIfNull(wins);
        ArgumentNullException.ThrowIfNull(channel);
        ArgumentNullException.ThrowIfNull(proxies);
        ArgumentNullException.ThrowIfNull(replayId);

        if (channel.IsAuthority)
        {
            ArgumentNullException.ThrowIfNull(rng);
        }
        else if (rng is not null)
        {
            throw new ArgumentException("镜像模式禁止传入随机源，rng 必须为 null。", nameof(rng));
        }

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
        _recorder = channel.IsAuthority ? recorder : null;
        if (_recorder is not null && _streamHub is not null)
        {
            _streamHub.AttachPanoramaRecorder(_recorder);
        }

        _traceRecorder = traceRecorder;
        _replayId = replayId;
        _replaySeed = channel.IsAuthority ? replaySeed : 0;

        _rules = config.Rules ?? MatchRules.FromContent(content);
        _rules.Validate();
        _deckTileIds = _rules.BuildPhysicalTileIds();

        _joker = _rules.Joker.Mode == JokerMode.FixedType && _rules.Joker.Type.HasValue
            ? _rules.Joker.Type.GetValueOrDefault()
            : default;
        _jokerActive = IsJokerActive(_joker);
        _jokerIndicator = null;
        _dealerStreakBonus = content.Variants.DealerStreakBonus;
        _followingBanker = content.Variants.FollowingBanker;
        _horseBonus = content.Variants.HorseBonus;
        _horseCount = _rules.HorseCount;
        _robbingKong = content.Variants.RobbingKong;
        _kongFlowerContract = content.Variants.KongFlowerContract;
        _twelveCardsContract = content.Variants.TwelveCardsContract;

        _verifier = new CardAndSkillVerifier(wins, _joker);
        _pongSkill = new PongSkill(_joker);
        _kongSkill = new KongSkill(_joker);
        _scheduler = new ActionScheduler(NullRequestRegistry.Instance);

        IBotPolicy? resolvedFallbackPolicy = channel.IsAuthority
            ? fallbackBotPolicy ?? new SimpleBotPolicy(_wins, _verifier)
            : null;
        Func<PlayerState, Tile, bool>? robbingKongPredicate = channel.IsAuthority
            ? LocalUiPlayerProxy.CreateRobbingKongPredicate(_wins, () => _joker)
            : null;
        for (byte seat = 0; seat < GameState.PlayerCount; seat++)
        {
            _originalProxies[seat] = proxies[seat];
            _activeProxies[seat] = proxies[seat];
            if (channel.IsAuthority)
            {
                _fallbackBots[seat] = new BotPlayerProxy(
                    seat,
                    resolvedFallbackPolicy!,
                    _config.TickRate,
                    () => _currentStepTick,
                    robbingKongPredicate);
            }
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

    /// <summary>终局同步后的回放随机种子；未终局或未携带时为 0。</summary>
    public ulong ResolvedReplaySeed => _resolvedReplaySeed;

    /// <summary>本场生效的玩法规则（D29）。</summary>
    public MatchRules Rules => _rules;

    /// <summary>当前局生效的鬼牌牌种；无鬼或尚未翻鬼时返回 <c>default(TileType)</c>。</summary>
    public TileType CurrentJoker => _joker;

    /// <summary>翻鬼模式下当前局翻出的指示牌；非翻鬼模式或尚未翻出时为 null。</summary>
    public Tile? CurrentJokerIndicator => _jokerIndicator;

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
        if (_channel.IsAuthority)
        {
            for (byte seat = 0; seat < GameState.PlayerCount; seat++)
            {
                SeatState state = _seatStates[seat].State;
                _channel.PublishSeatState(seat, state);
                _presentation.OnSeatStateChanged(seat, state);
            }
        }

        GameAction loop = _scheduler.CreateAction("IsomorphicGameLoop", RunGameLoop(), priority: 10, interruptible: false);
        _scheduler.Start(loop);
    }

    /// <summary>
    /// 推进一个逻辑 tick：权威端更新逻辑 tick 并扫描断线宽限；镜像端排空 <see cref="SyncKind.SeatControl"/>
    /// 且绝不按本地时钟或 Step 次数触发超时，再推进同一份同构协程。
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

        if (_channel.IsAuthority)
        {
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
            if (!_gameOver)
            {
                _recorder?.Flush();
            }
        }
        else
        {
            DrainMirrorSeatControls();
            if (!_gameOver)
            {
                _scheduler.Step(tick);
                DrainMirrorSeatControls();
            }
        }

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
