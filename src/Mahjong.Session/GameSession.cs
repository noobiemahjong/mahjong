using Mahjong.Core.Bot;
using Mahjong.Core.Content;
using Mahjong.Core.Flow;
using Mahjong.Core.Rules;
using Mahjong.Session.Stream;

namespace Mahjong.Session;

/// <summary>
/// 本地权威会话：持有唯一权威局面与计分账本，用单根动作协程按 tick 推进 8 局流程，
/// 接收命令、开闭请求、产出版本化事件流；不读时钟、不做 IO、无静态可变状态，实例之间零共享。
/// </summary>
/// <remarks>
/// 生命周期：构造后未开始；<see cref="Start"/> 只能调用一次并创建根动作；
/// <see cref="Step"/> 必须严格递增 tick；<see cref="Submit"/> 只记录应答，不推进局面；
/// <see cref="DrainEvents"/> 按 viewer 推进各自流的游标；<see cref="AttachRecorder"/> 只能在 <see cref="Start"/> 前装配一次。
/// </remarks>
public sealed partial class GameSession : IRequestRegistry, ISessionRequestSink
{
    /// <summary>全景观察座位：事件编码不过滤可见性。</summary>
    private const byte FullViewSeat = 255;

    private readonly SessionConfig _config;
    private readonly IWinChecker _wins;
    private readonly IRandomSource _rng;
    private readonly TileType _joker;
    private readonly bool _jokerActive;

    /// <summary>连庄奖励表，按连庄次数升序；空表表示变体关闭，任何连庄都不付。</summary>
    private readonly IReadOnlyList<int> _dealerStreakBonus;

    /// <summary>跟庄金额；0 表示变体关闭，非庄胡不付跟庄。</summary>
    private readonly int _followingBanker;

    /// <summary>中马金额；0 表示变体关闭，不翻马、无马事件、无支付。</summary>
    private readonly int _horseBonus;

    /// <summary>抢杠变体开关；关闭时不预判、不开抢杠窗口，补杠直接成立。</summary>
    private readonly bool _robbingKong;

    /// <summary>杠上开花承包变体开关；关闭时明杠补牌自摸按常规自摸结算，不重定向 payer。</summary>
    private readonly bool _kongFlowerContract;

    /// <summary>12 张落地承包变体开关；关闭时 4 明副露自摸按常规自摸结算。</summary>
    private readonly bool _twelveCardsContract;
    private readonly int _botDelayTicks;
    private readonly GameState _state = new();
    private readonly ScoreManager _scores = new();
    private readonly CardAndSkillVerifier _verifier;
    private readonly SimpleBotPolicy _botPolicy;
    private readonly PongSkill _pongSkill;
    private readonly KongSkill _kongSkill;
    private readonly SessionEventBuffer _events = new();
    private readonly SessionRequestRegistry _requests;
    private readonly ActionScheduler _scheduler;
    private readonly List<BotSubmission> _botQueue = [];
    private readonly HashSet<long> _answeredRequestIds = [];
    private string _replayId = string.Empty;
    private ISessionRecorder? _recorder;
    private bool _recorderAttached;
    private bool _pendingFlush;

    private long _tick;
    private bool _started;
    private bool _gameOver;
    private Tile? _lastDrawn;

    /// <summary>本回合最近一次摸牌的来源；只用于杠上开花位与承包判定，不进局面、不进状态哈希。</summary>
    private DrawSource _lastDrawSource;

    /// <summary>抢杠窗口内被抢的第 4 张；窗口关闭后清空，用于按请求 Kind 复核抢杠胡。</summary>
    private Tile? _robbingKongTile;

    /// <summary>
    /// 创建会话：校验配置并装配局面、计分、校验器、请求登记与调度器；不启动、不产事件。
    /// 鬼牌只取 <see cref="ContentCatalog.Joker"/> 的固定牌种，无鬼时用 <c>default(TileType)</c>；
    /// 计分变体只取 <see cref="ContentCatalog.Variants"/> 的连庄奖励表与跟庄金额，缺省即关闭（不付、不置位）。
    /// </summary>
    /// <param name="config">会话配置；真人座位/Bot 数组合与 tick/超时数值在此校验。</param>
    /// <param name="content">已加载内容目录；只读，用于取鬼牌规则与计分变体。</param>
    /// <param name="wins">胡牌判定器；判定期只读。</param>
    /// <param name="rng">随机源；只用于首局起庄与每局洗牌，Bot 不消费。</param>
    /// <exception cref="ArgumentNullException">任一参数为 null。</exception>
    /// <exception cref="ArgumentException">真人座位集合与 Bot 数组合非法（含 <see cref="SessionConfig.HumanSeats"/> 与 <see cref="SessionConfig.HumanSeat"/> 冲突）。</exception>
    /// <exception cref="ArgumentOutOfRangeException">
    /// 真人座位不在 0–3，或 TickRate/TurnTimeoutTicks/ResponseTimeoutTicks 小于 1；<c>ParamName</c> 为 <c>config</c>。
    /// </exception>
    public GameSession(SessionConfig config, ContentCatalog content, IWinChecker wins, IRandomSource rng)
    {
        ArgumentNullException.ThrowIfNull(config);
        ArgumentNullException.ThrowIfNull(content);
        ArgumentNullException.ThrowIfNull(wins);
        ArgumentNullException.ThrowIfNull(rng);

        bool[] humanSeats = ValidateConfig(config);

        _config = config;
        _humanSeats = humanSeats;
        Seats = Array.AsReadOnly(_seatStates);
        InitializeSeats();
        _wins = wins;
        _rng = rng;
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
        _botDelayTicks = ComputeBotDelayTicks(config.TickRate);
        _verifier = new CardAndSkillVerifier(wins, _joker);
        _botPolicy = new SimpleBotPolicy(wins, _verifier);
        _pongSkill = new PongSkill(_joker);
        _kongSkill = new KongSkill(_joker);
        _requests = new SessionRequestRegistry(_state, this);
        _scheduler = new ActionScheduler(this);
    }

    /// <summary>唯一权威局面；会话存活期间是同一实例。</summary>
    public GameState State => _state;

    /// <summary>最近一次成功 <see cref="Step"/> 的 tick；首次 Step 前为 0。</summary>
    public long Tick => _tick;

    /// <summary>是否已调用 <see cref="Start"/>。</summary>
    public bool IsStarted => _started;

    /// <summary>8 局是否已结束（已产出 GameEnded）。</summary>
    public bool IsGameOver => _gameOver;

    /// <summary>当前未结算请求，requestId 升序；无请求时为空只读列表。</summary>
    public IReadOnlyList<PendingRequest> ActiveRequests => _requests.OpenRequests;

    /// <summary>本会话的六条事件流：四条座位流、一条观战流与一条全景流；构造后即非 null。</summary>
    public ISessionStreamFactory Streams => _events.Streams;

    /// <summary>回放 id：未装配录制器时为空串；装配后恒为装配时传入的值。</summary>
    public string ReplayId => _replayId;

    /// <summary>
    /// 启动会话：按座位 0–3 产出 SeatStateChanged（真人 Online、其余 Bot），创建单根动作协程并交给调度器。
    /// 只推进流程到「等待第一次 Step」，不发牌、不产其它事件；重复调用抛异常。
    /// </summary>
    /// <exception cref="InvalidOperationException">已经启动过。</exception>
    public void Start()
    {
        if (_started)
        {
            throw new InvalidOperationException("会话已启动，Start 只能调用一次。");
        }

        _started = true;
        for (byte seat = 0; seat < GameState.PlayerCount; seat++)
        {
            _events.EmitSeatStateChanged(_tick, seat, (byte)_seatStates[seat].State);
        }

        GameAction loop = _scheduler.CreateAction("GameLoop", RunGameLoop(), priority: 10, interruptible: false);
        _scheduler.Start(loop);
    }

    /// <summary>
    /// 装配回放录制器：只允许在 <see cref="Start"/> 之前调用一次；录制只接全景流，未装配时录制为空实现。
    /// </summary>
    /// <param name="recorder">录制器；由回放文件任务实现，会话只按全景流新帧调用其四方法。</param>
    /// <param name="replayId">回放 id；空串表示未录制，合法性由回放文件任务校验。</param>
    /// <exception cref="ArgumentNullException">任一参数为 null。</param>
    /// <exception cref="InvalidOperationException">已经 <see cref="Start"/> 或已装配过录制器。</exception>
    public void AttachRecorder(ISessionRecorder recorder, string replayId)
    {
        ArgumentNullException.ThrowIfNull(recorder);
        ArgumentNullException.ThrowIfNull(replayId);

        if (_started)
        {
            throw new InvalidOperationException("录制器必须在 Start 之前装配。");
        }

        if (_recorderAttached)
        {
            throw new InvalidOperationException("录制器已经装配。");
        }

        _recorderAttached = true;
        _recorder = recorder;
        _replayId = replayId;
        _events.FrameSink = RecordFrame;
    }

    /// <summary>
    /// 推进一个逻辑 tick：先处理到期 Bot 应答，再让调度器结算请求并推进动作协程，最后记录 tick。
    /// Bot 应答与人类应答共用 <see cref="Submit"/> 的到达批次口径（D13）：本方法前两步仍在旧 <see cref="Tick"/> 下提交，
    /// 因此 Step(t) 内的 Bot 记 t-1，与上一 Step 之后的人类提交同批；最后一步才把 <see cref="Tick"/> 推进到 t。
    /// 未启动抛异常；tick 必须严格大于 <see cref="Tick"/>。
    /// </summary>
    /// <param name="tick">本次逻辑 tick。</param>
    /// <exception cref="InvalidOperationException">尚未 <see cref="Start"/>。</exception>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="tick"/> 不大于 <see cref="Tick"/>。</exception>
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

        if (_gameOver)
        {
            // 终局后只推进逻辑时钟：不处理请求、不产事件、不改局面。
            _tick = tick;
            return;
        }

        // 宽限到期扫描定序在 Step 最前：先于 ProcessBotQueue 与调度器，同 tick 到期即落 Bot（T-3 §3/C3）。
        ScanGraceDeadlines(tick);
        ProcessBotQueue(tick);
        _scheduler.Step(tick);
        _tick = tick;
        FlushRecording();
    }

    /// <summary>
    /// 提交一条命令：校验座位、开放请求、动词位与动作合法性，全部通过后只把命令记录为该请求的应答；
    /// 不推进局面、不产事件、不推进 tick。任何非法输入/状态都返回 false 与非空原因，不抛异常。
    /// 到达批次 arrivalSeq 取调用时的 <see cref="Tick"/>，即最近一次已完成 Step 的 tick（D13）：
    /// Step(t) 内 Bot 在 Tick 更新前提交记 t-1，与上一 Step 之后的人类提交同批。
    /// </summary>
    /// <param name="command">玩家命令；座位、动词、槽位与请求 id 由本方法校验。</param>
    /// <returns>接受时 <see cref="SubmitResult.RequestId"/> 为被应答请求 id；拒绝时为 0。</returns>
    public SubmitResult Submit(GameCommand command) => SubmitCore(command);

    /// <summary>
    /// 增量读取事件：返回 viewer 对应流中自该 viewer 上次读取以来新增的事件；只推进该 viewer 的游标。
    /// 同一 viewer 第二次读取为空，不同 viewer 各自完整；未启动时返回空列表，不返回 null。
    /// </summary>
    /// <param name="viewerSeat">观察座位 0–3；255 表示全景。</param>
    /// <returns>按产出顺序排列的事件快照。</returns>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="viewerSeat"/> 不在 0–3 且不等于 255；该判断先于未启动判断。</exception>
    public IReadOnlyList<SessionEvent> DrainEvents(byte viewerSeat)
    {
        if (viewerSeat != FullViewSeat && viewerSeat >= GameState.PlayerCount)
        {
            throw new ArgumentOutOfRangeException(nameof(viewerSeat), viewerSeat, "观察座位必须是 0–3 或 255。");
        }

        if (!_started)
        {
            return Array.Empty<SessionEvent>();
        }

        return _events.Drain(viewerSeat);
    }

    /// <summary>接收全景流新帧：写入异常只停录并调一次 Fail，不抛出，不影响对局推进。</summary>
    private void RecordFrame(StreamFrame frame)
    {
        if (_recorder is not ISessionRecorder recorder)
        {
            return;
        }

        try
        {
            recorder.Write(frame);
            _pendingFlush = true;
        }
        catch (Exception)
        {
            StopRecording("写入录制帧失败。");
        }
    }

    /// <summary>本 Step 有新录制帧时刷新一次；刷新异常只停录并调一次 Fail，不抛出。</summary>
    private void FlushRecording()
    {
        if (!_pendingFlush)
        {
            return;
        }

        _pendingFlush = false;
        if (_recorder is not ISessionRecorder recorder)
        {
            return;
        }

        try
        {
            recorder.Flush();
        }
        catch (Exception)
        {
            StopRecording("刷新录制失败。");
        }
    }

    /// <summary>正常收尾：暂停接帧、调一次 Complete；异常转一次 Fail，不抛出、不改对局结果。</summary>
    private void CompleteRecording(string finalStateHash)
    {
        if (_recorder is not ISessionRecorder recorder)
        {
            return;
        }

        _recorder = null;
        _events.FrameSink = null;
        _pendingFlush = false;
        try
        {
            recorder.Complete(finalStateHash);
        }
        catch (Exception)
        {
            FailRecording(recorder, "录制收尾失败。");
        }
    }

    /// <summary>停录：清空接帧口与刷新标记，并对当前录制器调一次 Fail；之后写与收尾均为空操作。</summary>
    private void StopRecording(string reason)
    {
        if (_recorder is not ISessionRecorder recorder)
        {
            return;
        }

        _recorder = null;
        _events.FrameSink = null;
        _pendingFlush = false;
        FailRecording(recorder, reason);
    }

    /// <summary>调用 Fail；Fail 自身抛异常时吞掉，保持对局推进不受录制影响。</summary>
    private static void FailRecording(ISessionRecorder recorder, string reason)
    {
        try
        {
            recorder.Fail(reason);
        }
        catch (Exception)
        {
            // 录制失败隔离：Fail 再抛也只视为一次失败收尾，不改变 Step/Submit 结果。
        }
    }

    /// <summary>调度器每 tick 的请求结算入口：转发给请求登记表（超时/取消/响应窗口关闭在此产出）。</summary>
    void IRequestRegistry.BeginTick(long tick) => ((IRequestRegistry)_requests).BeginTick(tick);

    /// <summary>调度器解除 WaitRequest 时的消费入口：与 <see cref="SessionRequestRegistry.TakeOutcome"/> 共享一次性消费状态。</summary>
    bool IRequestRegistry.TryConsume(long requestId, out RequestOutcome outcome) =>
        ((IRequestRegistry)_requests).TryConsume(requestId, out outcome);

    /// <summary>请求已打开：写 RequestOpened 事件（响应窗口在载荷处收窄允许位），Bot 驱动座位按固定延迟挂起到期应答。</summary>
    void ISessionRequestSink.RequestOpened(PendingRequest request)
    {
        _events.EmitRequestOpened(_scheduler.Tick, NarrowResponseAllowed(request));
        if (_seatStates[request.Seat].BotDriven)
        {
            _botQueue.Add(new BotSubmission(request.RequestId, _scheduler.Tick + _botDelayTicks, request.Seat));
        }
    }

    /// <summary>
    /// 收窄响应窗口请求对外发出的允许位：登记表给出响应目标（窗口弃牌）时，用校验器对该请求座复核碰与明杠，
    /// 去掉不可能成立的位。只作用于事件载荷；登记表里的 <see cref="PendingRequest.Allowed"/> 与
    /// <see cref="SubmitCore"/> 的拒绝判据保持原语义，非响应窗口请求原样返回。
    /// </summary>
    private PendingRequest NarrowResponseAllowed(PendingRequest request)
    {
        if (!_requests.TryGetResponseTarget(request.RequestId, out Tile target))
        {
            return request;
        }

        PlayerState responder = _state.Players[request.Seat];
        AllowedVerbs allowed = request.Allowed;
        if (!_verifier.Verify(_state, responder, SkillId.Pong, card: null, targetCard: target))
        {
            allowed &= ~AllowedVerbs.Pong;
        }

        if (!_verifier.Verify(_state, responder, SkillId.Kong, card: null, targetCard: target))
        {
            allowed &= ~AllowedVerbs.Kong;
        }

        return allowed == request.Allowed ? request : request with { Allowed = allowed };
    }

    /// <summary>请求已结算：写 RequestClosed 事件；Answered 且非 null 才携带应答命令。</summary>
    void ISessionRequestSink.RequestClosed(PendingRequest request, RequestOutcomeKind outcome, GameCommand? answer)
    {
        _answeredRequestIds.Remove(request.RequestId);
        _events.EmitRequestClosed(_scheduler.Tick, request, outcome, answer);
    }

    /// <summary>
    /// 提交核心路径：人类与 Bot 共用；只记录应答，不推进局面。
    /// arrivalSeq 使用调用时的 <see cref="Tick"/>（最近一次已完成 Step 的 tick，D13）；Bot 在 <see cref="Step"/>
    /// 更新 Tick 之前提交，因此记上一 tick 批次。
    /// </summary>
    private SubmitResult SubmitCore(GameCommand command)
    {
        if (!_started)
        {
            return Reject("会话尚未启动。");
        }

        if (_gameOver)
        {
            return Reject("整场已结束，不能再提交命令。");
        }

        if (command.Seat >= GameState.PlayerCount)
        {
            return Reject("命令座位必须在 0–3。");
        }

        if (!_requests.TryFindOpen(command.Seat, command.RequestId, out PendingRequest request))
        {
            return Reject("该座位没有匹配的开放请求。");
        }

        if (!TryMapVerb(command.Verb, out AllowedVerbs verbFlag) || (request.Allowed & verbFlag) == 0)
        {
            return Reject("请求不允许该动词。");
        }

        string? invalid = ValidateAnswer(command, request);
        if (invalid is not null)
        {
            return new SubmitResult(false, invalid, 0);
        }

        if (!_requests.TryRecordAnswer(request, command, _tick))
        {
            return Reject("请求已应答、已结算或到达过晚。");
        }

        _answeredRequestIds.Add(request.RequestId);
        return new SubmitResult(true, null, request.RequestId);
    }

    /// <summary>按动作类型复核应答合法性；合法返回 null，否则返回拒绝原因。</summary>
    private string? ValidateAnswer(GameCommand command, PendingRequest request)
    {
        PlayerState player = _state.Players[command.Seat];
        switch (command.Verb)
        {
            case CommandVerb.Pass:
                return null;

            case CommandVerb.Discard:
                if ((uint)command.Slot >= (uint)player.Hand.Count)
                {
                    return "出牌槽位越界。";
                }

                Tile tile = player.Hand[command.Slot];
                if (command.CardId != 0 && command.CardId != tile.Id)
                {
                    return "出牌牌 id 与槽位不一致。";
                }

                return _verifier.Verify(_state, player, skill: null, card: tile, targetCard: null)
                    ? null
                    : "当前局面不允许出这张牌。";

            case CommandVerb.Pong:
                if (!_requests.TryGetResponseTarget(request.RequestId, out Tile pongTarget))
                {
                    return "当前请求没有可响应的弃牌。";
                }

                return _verifier.Verify(_state, player, SkillId.Pong, card: null, targetCard: pongTarget)
                    ? null
                    : "当前局面不允许碰。";

            case CommandVerb.Kong:
                if (_requests.TryGetResponseTarget(request.RequestId, out Tile kongTarget))
                {
                    return _verifier.Verify(_state, player, SkillId.Kong, card: null, targetCard: kongTarget)
                        ? null
                        : "当前局面不允许明杠。";
                }

                return _verifier.Verify(_state, player, SkillId.Kong, card: _lastDrawn, targetCard: null)
                    ? null
                    : "当前局面不允许暗杠或补杠。";

            case CommandVerb.Win:
                // 抢杠胡的胡牌张是被抢的第 4 张，不在应答者手里：按 Kind 分流，绝不能落到 SelfDrawn 判定。
                if (request.Kind == RequestKind.RobbingKong)
                {
                    if (_robbingKongTile is not Tile fourthTile)
                    {
                        return "当前没有可抢的补杠牌。";
                    }

                    return CanRobbingKongWin(player, fourthTile)
                        ? null
                        : "当前手牌不能抢杠胡。";
                }

                if (_verifier.Verify(_state, player, SkillId.SelfDrawnWith7Pairs, card: null, targetCard: null))
                {
                    return null;
                }

                return _verifier.Verify(_state, player, SkillId.SelfDrawn, card: null, targetCard: null)
                    ? null
                    : "当前手牌不能自摸。";

            default:
                return "未定义的命令动词。";
        }
    }

    /// <summary>把动词映射为允许位；未定义取值返回 false。</summary>
    private static bool TryMapVerb(CommandVerb verb, out AllowedVerbs allowed)
    {
        switch (verb)
        {
            case CommandVerb.Discard:
                allowed = AllowedVerbs.Discard;
                return true;
            case CommandVerb.Pong:
                allowed = AllowedVerbs.Pong;
                return true;
            case CommandVerb.Kong:
                allowed = AllowedVerbs.Kong;
                return true;
            case CommandVerb.Win:
                allowed = AllowedVerbs.Win;
                return true;
            case CommandVerb.Pass:
                allowed = AllowedVerbs.Pass;
                return true;
            default:
                allowed = AllowedVerbs.None;
                return false;
        }
    }

    /// <summary>处理已到期的 Bot 应答：按 requestId 升序逐条决策并走与人类相同的提交路径。</summary>
    private void ProcessBotQueue(long tick)
    {
        if (_botQueue.Count == 0)
        {
            return;
        }

        List<BotSubmission> due = [];
        for (int index = 0; index < _botQueue.Count;)
        {
            BotSubmission submission = _botQueue[index];
            if (submission.DueTick <= tick)
            {
                due.Add(submission);
                _botQueue.RemoveAt(index);
            }
            else
            {
                index++;
            }
        }

        if (due.Count == 0)
        {
            return;
        }

        due.Sort(static (left, right) => left.RequestId.CompareTo(right.RequestId));
        foreach (BotSubmission submission in due)
        {
            ExecuteBot(submission);
        }
    }

    /// <summary>
    /// 执行一条 Bot 应答；请求已被结算时跳过，决策被拒视为 bug 抛异常。
    /// 抢杠请求在会话侧按 Kind 分流：能抢杠胡出 Win，否则 Pass（Core <see cref="SimpleBotPolicy"/> 不识别该请求种类）。
    /// </summary>
    private void ExecuteBot(BotSubmission submission)
    {
        if (!_requests.TryFindOpen(submission.Seat, submission.RequestId, out PendingRequest request))
        {
            return;
        }

        // 该请求已被别的提交应答（例如宿主越权代答 Bot 座位）：Bot 不再重复应答，避免制造一次「被拒」的 bug 路径。
        if (_answeredRequestIds.Contains(request.RequestId))
        {
            return;
        }

        if (request.Kind == RequestKind.RobbingKong)
        {
            if (_robbingKongTile is not Tile fourthTile)
            {
                throw new InvalidOperationException("抢杠请求结算时缺少被抢的第 4 张牌。");
            }

            CommandVerb robbingVerb = CanRobbingKongWin(_state.Players[request.Seat], fourthTile)
                ? CommandVerb.Win
                : CommandVerb.Pass;
            GameCommand robbingCommand = new(0, 0, submission.Seat, robbingVerb, 0, 0, request.RequestId);
            SubmitResult robbingResult = SubmitCore(robbingCommand);
            if (!robbingResult.Accepted)
            {
                throw new InvalidOperationException($"Bot 对抢杠请求 {request.RequestId} 的决策被拒：{robbingResult.Reason}");
            }

            return;
        }

        BotContext context = CreateBotContext(request);
        BotDecision decision = _botPolicy.Decide(context);
        GameCommand command = ConvertBotDecision(submission.Seat, request.RequestId, decision);
        SubmitResult result = SubmitCore(command);
        if (!result.Accepted)
        {
            throw new InvalidOperationException($"Bot 对请求 {request.RequestId} 的决策被拒：{result.Reason}");
        }
    }

    /// <summary>按请求种类构造 Bot 上下文：响应窗口给目标弃牌与碰/杠；自己回合给摸到的牌。</summary>
    private BotContext CreateBotContext(PendingRequest request)
    {
        PlayerState player = _state.Players[request.Seat];
        if (_requests.TryGetResponseTarget(request.RequestId, out Tile target))
        {
            return new BotContext(
                _state,
                player,
                new[] { SkillId.Pong, SkillId.Kong },
                _rng,
                targetCard: target,
                lastDrawn: null);
        }

        return request.Kind == RequestKind.Win
            ? new BotContext(
                _state,
                player,
                new[] { SkillId.SelfDrawn, SkillId.SelfDrawnWith7Pairs },
                _rng,
                lastDrawn: _lastDrawn)
            : new BotContext(
                _state,
                player,
                Array.Empty<SkillId>(),
                _rng,
                lastDrawn: _lastDrawn);
    }

    /// <summary>把 Bot 决策转换为命令：技能→动词，出牌→手牌槽位；两者皆空→过，两者皆非空视为 bug。</summary>
    private GameCommand ConvertBotDecision(byte seat, long requestId, BotDecision decision)
    {
        if (decision.Skill is SkillId skill)
        {
            if (decision.Card is not null)
            {
                throw new InvalidOperationException("Bot 决策同时给出技能与出牌，属于 bug。");
            }

            CommandVerb verb = skill switch
            {
                SkillId.Pong => CommandVerb.Pong,
                SkillId.Kong => CommandVerb.Kong,
                SkillId.SelfDrawn or SkillId.SelfDrawnWith7Pairs => CommandVerb.Win,
                _ => throw new InvalidOperationException($"Bot 选择了不支持的技能 {skill}。"),
            };
            return new GameCommand(0, 0, seat, verb, 0, 0, requestId);
        }

        if (decision.Card is Tile card)
        {
            int slot = _state.Players[seat].Hand.IndexOf(card);
            if (slot < 0)
            {
                throw new InvalidOperationException("Bot 选择了不在手中的牌，属于 bug。");
            }

            return new GameCommand(0, 0, seat, CommandVerb.Discard, slot, card.Id, requestId);
        }

        return new GameCommand(0, 0, seat, CommandVerb.Pass, 0, 0, requestId);
    }

    /// <summary>该座位是否由真人操作；构造时解析的真人集合之外都算 Bot。</summary>
    private bool IsHumanSeat(byte seat) => _humanSeats[seat];

    /// <summary>
    /// 配置校验：解析真人座位集合并与 Bot 数配对，再校验 tick/超时下界；ParamName 统一为 <c>config</c>。
    /// </summary>
    /// <param name="config">会话配置。</param>
    /// <returns>解析后的逐座真人标记，供构造初始化座位状态。</returns>
    /// <exception cref="ArgumentOutOfRangeException">真人座位不在 0–3，或 tick/超时小于 1。</exception>
    /// <exception cref="ArgumentException">真人座位集合与 <see cref="SessionConfig.HumanSeat"/> 冲突，或 Bot 数不等于 4 减真人数。</exception>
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

    /// <summary>
    /// 解析真人座位集合：<see cref="SessionConfig.HumanSeats"/> 为 null 时由 <see cref="SessionConfig.HumanSeat"/> 推导
    /// （<c>null</c> 视为没有真人）；两者都给出时集合必须恰为 <c>{HumanSeat}</c>。
    /// </summary>
    /// <param name="config">会话配置。</param>
    /// <returns>逐座真人标记，下标即座位号。</returns>
    /// <exception cref="ArgumentOutOfRangeException">集合内座位或 <see cref="SessionConfig.HumanSeat"/> 不在 0–3。</exception>
    /// <exception cref="ArgumentException">集合与 <see cref="SessionConfig.HumanSeat"/> 冲突。</exception>
    private static bool[] ResolveHumanSeats(SessionConfig config)
    {
        bool[] humanSeats = new bool[GameState.PlayerCount];
        if (config.HumanSeats is null)
        {
            if (config.HumanSeat is byte single)
            {
                RequireSeatInRange(single);
                humanSeats[single] = true;
            }

            return humanSeats;
        }

        foreach (byte seat in config.HumanSeats)
        {
            RequireSeatInRange(seat);
            humanSeats[seat] = true;
        }

        if (config.HumanSeat is byte declared
            && (config.HumanSeats.Count != 1 || !config.HumanSeats.Contains(declared)))
        {
            throw new ArgumentException("HumanSeats 必须恰为 { HumanSeat }，或把 HumanSeat 置空。", "config");
        }

        return humanSeats;
    }

    /// <summary>真人座位越界断言；ParamName 固定为 <c>config</c>，与会话配置的其他校验一致。</summary>
    private static void RequireSeatInRange(byte seat)
    {
        if (seat >= GameState.PlayerCount)
        {
            throw new ArgumentOutOfRangeException("config", seat, "真人座位必须在 0–3。");
        }
    }

    /// <summary>Bot 应答延迟：max(1, ceil(TickRate × 300 / 1000)) tick。</summary>
    private static int ComputeBotDelayTicks(int tickRate)
    {
        long delay = (((long)tickRate * 300) + 999) / 1000;
        if (delay < 1)
        {
            delay = 1;
        }

        return delay > int.MaxValue ? int.MaxValue : (int)delay;
    }

    /// <summary>鬼牌是否生效：花色落在 1–5 表示有鬼，<c>default(TileType)</c> 的花色 0 表示无鬼。</summary>
    private static bool IsJokerActive(TileType joker) =>
        (byte)joker.Suit >= (byte)SuitType.Character && (byte)joker.Suit <= (byte)SuitType.Dragon;

    /// <summary>拒绝结果：Accepted=false、非空原因、RequestId=0。</summary>
    private static SubmitResult Reject(string reason) => new(false, reason, 0);

    /// <summary>待处理的 Bot 应答：请求 id、到期 tick 与座位。</summary>
    private readonly record struct BotSubmission(long RequestId, long DueTick, byte Seat);

    /// <summary>
    /// 本回合最近一次摸牌来源：普通墙头摸牌、明杠补牌、补杠补牌、暗杠补牌。
    /// 只用于 <see cref="ScoreActionType.KongUpFlower"/> 与杠上开花承包的 payer 判定，属会话私有状态，
    /// 不进 <see cref="GameState"/>、不进状态哈希、不进协议。
    /// </summary>
    private enum DrawSource : byte
    {
        /// <summary>普通墙头摸牌，或已出牌/碰后没有摸牌。</summary>
        Normal = 0,

        /// <summary>明杠（响应弃牌的杠）补牌。</summary>
        KongExposed = 1,

        /// <summary>补杠补牌。</summary>
        KongSupplement = 2,

        /// <summary>暗杠补牌。</summary>
        KongConcealed = 3,
    }

    /// <summary>自己回合杠的提交结果：抢杠成立时携带赢家座位；未成立时两字段保持初值。</summary>
    private sealed class SelfKongCommitResult
    {
        /// <summary>抢杠是否成立（成立时本局直接结算，补杠取消）。</summary>
        public bool RobbingKongWon;

        /// <summary>抢杠赢家座位；未成立为 <see cref="Meld.NoTargetSeat"/>。</summary>
        public byte WinnerSeat = Meld.NoTargetSeat;
    }
}
