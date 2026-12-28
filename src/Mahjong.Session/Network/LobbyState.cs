namespace Mahjong.Session.Network;

/// <summary>大厅命令动词：protocol §3 的 verb 6/7。不新增 <c>CommandVerb</c> 值（D-M2-21）。</summary>
public static class LobbyVerbs
{
    /// <summary>房主开始对局。</summary>
    public const byte Start = 6;

    /// <summary>座位就绪（幂等）。<c>slot=0</c> 设为已准备，<c>slot=1</c> 取消准备。</summary>
    public const byte Ready = 7;

    /// <summary><see cref="Ready"/> 的 slot：设为已准备。</summary>
    public const ushort ReadySlotSet = 0;

    /// <summary><see cref="Ready"/> 的 slot：取消准备。</summary>
    public const ushort ReadySlotCancel = 1;

    /// <summary><see cref="Ready"/> 的 slot：对局中玩家主动退出，服务端立即交由 Bot 接管并断开连接。</summary>
    public const ushort ReadySlotVoluntaryLeave = 2;

    /// <summary><see cref="Ready"/> 的 slot：大结算后玩家点击「返回房间」，清除自身结算中状态。</summary>
    public const ushort ReadySlotReturnToLobby = 3;
}

/// <summary>大厅命令处理结论：非大厅命令、已消费、或需要宿主创建并启动会话。</summary>
public enum LobbyCommandResult : byte
{
    /// <summary>不是 verb 6/7：按普通命令继续走命令入站（U5）。</summary>
    NotLobby = 0,

    /// <summary>是大厅命令但无状态变化或被忽略（非房主 Start、未加入座位的 Ready 等）。</summary>
    Handled = 1,

    /// <summary>需要宿主按 <see cref="LobbyStartPlan"/> 创建并启动会话。</summary>
    StartRequested = 2,
}

/// <summary>
/// 开局输入计划：<c>HumanSeats</c> = 已加入座位、<c>BotCount</c> = 4 − Players（T-2 §3、S11）。
/// </summary>
/// <param name="HumanSeats">已加入的真人座位集合。</param>
/// <param name="BotCount">Bot 补位数。</param>
public readonly record struct LobbyStartPlan(IReadOnlySet<byte> HumanSeats, byte BotCount)
{
    /// <summary>按计划派生会话配置；<c>HumanSeat</c> 置 null，避免与集合冲突（S5）。</summary>
    /// <param name="template">宿主给定的缺省配置；null 时用 tick 率默认值。</param>
    /// <returns>可直接交给 <c>ISessionHostFactory.Create</c> 的配置。</returns>
    public SessionConfig ToSessionConfig(SessionConfig? template)
    {
        SessionConfig baseConfig = template ?? new SessionConfig(null, BotCount);
        return baseConfig with { HumanSeat = null, HumanSeats = HumanSeats, BotCount = BotCount };
    }
}

/// <summary>
/// 大厅状态机：五字段大厅态、房主座位、Ready 位图与两条开局路径（房主 Start / 四座全 Ready）。
/// 只改自身状态，不建会话、不发帧、不碰连接；会话创建由调用方经
/// <see cref="HandleCommand"/> 的工厂委托完成，单线程使用（宿主 Pump）。
/// </summary>
public sealed class LobbyState
{
    private readonly bool[] _joined = new bool[LobbyStatePayload.SeatCount];
    private readonly bool[] _ready = new bool[LobbyStatePayload.SeatCount];
    private readonly bool[] _settling = new bool[LobbyStatePayload.SeatCount];
    private byte _hostSeat = LobbyStatePayload.NoHost;
    private byte _state = LobbyStates.Waiting;

    /// <summary>当前大厅态快照。</summary>
    public LobbyStatePayload Snapshot => new(_state, (byte)PlayerCount, LobbyStatePayload.SeatCount, ReadyMask, _hostSeat, SettlingMask);

    /// <summary>是否等待开局。</summary>
    public bool IsWaiting => _state == LobbyStates.Waiting;

    /// <summary>是否对局中。</summary>
    public bool IsPlaying => _state == LobbyStates.Playing;

    /// <summary>房间是否已关闭。</summary>
    public bool IsClosed => _state == LobbyStates.Closed;

    /// <summary>已加入玩家数 0–4。</summary>
    public int PlayerCount
    {
        get
        {
            int count = 0;
            foreach (bool joined in _joined)
            {
                if (joined)
                {
                    count++;
                }
            }

            return count;
        }
    }

    /// <summary>房主座位 0–3；尚无房主为 255。首个 role=0 加入的座位即房主，观战/换绑/托管不改。</summary>
    public byte HostSeat => _hostSeat;

    /// <summary>Ready 位图，只在已加入座位上有意义。</summary>
    public byte ReadyMask
    {
        get
        {
            byte mask = 0;
            for (byte seat = 0; seat < LobbyStatePayload.SeatCount; seat++)
            {
                if (_ready[seat])
                {
                    mask |= (byte)(1 << seat);
                }
            }

            return mask;
        }
    }

    /// <summary>大结算后仍在看结算页面的座位位图，只在已加入座位上有意义。</summary>
    public byte SettlingMask
    {
        get
        {
            byte mask = 0;
            for (byte seat = 0; seat < LobbyStatePayload.SeatCount; seat++)
            {
                if (_settling[seat])
                {
                    mask |= (byte)(1 << seat);
                }
            }

            return mask;
        }
    }

    /// <summary>四座全加入且全部 Ready 且无结算中（自动开局条件，D-M2-46）。</summary>
    public bool AllReady => PlayerCount == LobbyStatePayload.SeatCount && ReadyMask == 0x0F && SettlingMask == 0;

    /// <summary>登记一个玩家座位；首个加入者成为房主。只在 Waiting 期生效。</summary>
    /// <param name="seat">座位 0–3。</param>
    /// <returns>大厅态发生了变化返回 true。</returns>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="seat"/> 不在 0–3。</exception>
    public bool Join(byte seat)
    {
        ValidateSeat(seat);
        if (!IsWaiting || _joined[seat] || PlayerCount >= LobbyStatePayload.SeatCount)
        {
            return false;
        }

        _joined[seat] = true;
        _ready[seat] = false;
        _settling[seat] = false;
        if (_hostSeat == LobbyStatePayload.NoHost)
        {
            _hostSeat = seat;
        }

        return true;
    }

    /// <summary>移除一个玩家座位并清掉它的 Ready 位；可选在房主离座时顺延给最小已加入座位。只在 Waiting 期生效。</summary>
    /// <param name="seat">座位 0–3。</param>
    /// <param name="reassignHost">为 true 且离座者是房主时，顺延给下一个已加入座位（无人则置 <see cref="LobbyStatePayload.NoHost"/>）。</param>
    /// <returns>大厅态发生了变化返回 true。</returns>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="seat"/> 不在 0–3。</exception>
    public bool Leave(byte seat, bool reassignHost = false)
    {
        ValidateSeat(seat);
        if (!IsWaiting || !_joined[seat])
        {
            return false;
        }

        _joined[seat] = false;
        _ready[seat] = false;
        _settling[seat] = false;
        if (reassignHost && _hostSeat == seat)
        {
            _hostSeat = LobbyStatePayload.NoHost;
            for (byte candidate = 0; candidate < LobbyStatePayload.SeatCount; candidate++)
            {
                if (_joined[candidate])
                {
                    _hostSeat = candidate;
                    break;
                }
            }
        }

        return true;
    }

    /// <summary>清除指定已加入座位的结算中状态（Waiting 期生效）。</summary>
    /// <param name="seat">座位 0–3。</param>
    /// <returns>状态实际变化返回 true。</returns>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="seat"/> 不在 0–3。</exception>
    public bool ClearSettling(byte seat)
    {
        ValidateSeat(seat);
        if (!IsWaiting || !_joined[seat] || !_settling[seat])
        {
            return false;
        }

        _settling[seat] = false;
        return true;
    }

    /// <summary>设置一个已加入座位的 Ready 位；同时清除该座结算中状态。重复设置同一值且无结算态变化是幂等的。</summary>
    /// <param name="seat">座位 0–3。</param>
    /// <param name="ready">目标状态。</param>
    /// <returns>Ready 位或结算态实际变化返回 true。</returns>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="seat"/> 不在 0–3。</exception>
    public bool SetReady(byte seat, bool ready)
    {
        ValidateSeat(seat);
        if (!IsWaiting || !_joined[seat])
        {
            return false;
        }

        bool settlingChanged = _settling[seat];
        _settling[seat] = false;
        bool readyChanged = _ready[seat] != ready;
        _ready[seat] = ready;
        return readyChanged || settlingChanged;
    }

    /// <summary>
    /// 处理一条大厅命令。verb 6 校验房主座位与人数、verb 7 幂等设置或取消 Ready；命中开局时调用
    /// <paramref name="startSession"/> 建会话并在成功返回后转 <see cref="LobbyStates.Playing"/>。
    /// </summary>
    /// <param name="verb">命令动词；只有 6/7 属于大厅。</param>
    /// <param name="seat">发起命令的连接座位 0–3。</param>
    /// <param name="startSession">建会话委托；返回 null 表示创建失败，状态保持 Waiting。</param>
    /// <param name="startedSession">需要启动的会话；未开局为 null。</param>
    /// <param name="slot">Ready 命令的目标标志：<see cref="LobbyVerbs.ReadySlotSet"/> 准备，<see cref="LobbyVerbs.ReadySlotCancel"/> 取消准备。</param>
    /// <returns>命令归属与是否需要宿主启动会话。</returns>
    /// <exception cref="ArgumentNullException"><paramref name="startSession"/> 为 null。</exception>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="seat"/> 不在 0–3。</exception>
    public LobbyCommandResult HandleCommand(
        byte verb,
        byte seat,
        Func<LobbyStartPlan, GameSession?> startSession,
        out GameSession? startedSession,
        ushort slot = LobbyVerbs.ReadySlotSet)
    {
        ArgumentNullException.ThrowIfNull(startSession);
        ValidateSeat(seat);
        startedSession = null;

        if (verb == LobbyVerbs.Start)
        {
            ClearSettling(seat);
            if (!TryStart(seat, out LobbyStartPlan plan))
            {
                return LobbyCommandResult.Handled;
            }

            return StartWith(plan, startSession, out startedSession);
        }

        if (verb == LobbyVerbs.Ready)
        {
            if (slot == LobbyVerbs.ReadySlotReturnToLobby)
            {
                ClearSettling(seat);
                return LobbyCommandResult.Handled;
            }

            bool ready = slot == LobbyVerbs.ReadySlotSet;
            if (!SetReady(seat, ready) || !ready || !AllReady || !TryAutoStart(out LobbyStartPlan plan))
            {
                return LobbyCommandResult.Handled;
            }

            return StartWith(plan, startSession, out startedSession);
        }

        return LobbyCommandResult.NotLobby;
    }

    /// <summary>转 Closed；<c>GameEnded</c> 后由宿主调用，转后 Join/SetReady/开局都不再生效。</summary>
    public void Close() => _state = LobbyStates.Closed;

    /// <summary>对局结束后返回 Waiting 态：清零全部座位的 Ready 位，保留已加入座位与房主座位。</summary>
    /// <param name="markSeatedAsSettling">为 true 时把当前已加入座位标为大结算结算中；否则清零结算中标志。</param>
    public void ResetToWaiting(bool markSeatedAsSettling = false)
    {
        _state = LobbyStates.Waiting;
        for (int seat = 0; seat < _ready.Length; seat++)
        {
            _ready[seat] = false;
            _settling[seat] = markSeatedAsSettling && _joined[seat];
        }
    }

    private LobbyCommandResult StartWith(
        LobbyStartPlan plan,
        Func<LobbyStartPlan, GameSession?> startSession,
        out GameSession? startedSession)
    {
        GameSession? session = startSession(plan);
        if (session is null)
        {
            startedSession = null;
            return LobbyCommandResult.Handled;
        }

        _state = LobbyStates.Playing;
        for (int seat = 0; seat < _settling.Length; seat++)
        {
            _settling[seat] = false;
        }

        startedSession = session;
        return LobbyCommandResult.StartRequested;
    }

    private bool TryStart(byte seat, out LobbyStartPlan plan)
    {
        plan = default;
        if (!IsWaiting || !_joined[seat] || seat != _hostSeat || PlayerCount < 1)
        {
            return false;
        }

        // 硬防御：仍有其他已入座真人处于大结算结算中时拒绝开始。
        if ((SettlingMask & ~(1 << seat)) != 0)
        {
            return false;
        }

        plan = CreatePlan();
        return true;
    }

    private bool TryAutoStart(out LobbyStartPlan plan)
    {
        plan = default;
        if (!IsWaiting || !AllReady)
        {
            return false;
        }

        plan = CreatePlan();
        return true;
    }

    private LobbyStartPlan CreatePlan()
    {
        HashSet<byte> seats = [];
        for (byte seat = 0; seat < LobbyStatePayload.SeatCount; seat++)
        {
            if (_joined[seat])
            {
                seats.Add(seat);
            }
        }

        return new LobbyStartPlan(seats, (byte)(LobbyStatePayload.SeatCount - seats.Count));
    }

    private static void ValidateSeat(byte seat)
    {
        if (seat >= LobbyStatePayload.SeatCount)
        {
            throw new ArgumentOutOfRangeException(nameof(seat), seat, "座位必须是 0–3。");
        }
    }
}
