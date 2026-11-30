using Mahjong.Core.Flow;
using Mahjong.Core.Rules;
using Mahjong.Session.Stream;

namespace Mahjong.Session;

/// <summary>
/// 座位状态编码：0–3。数值与 <c>SeatStateChanged</c>(0x19) 载荷的状态字节、宿主 <c>Sync kind 2</c> 同值。
/// 状态只决定该座请求由谁应答，不写 <see cref="Mahjong.Core.Rules.GameState"/>、不进 <c>RoundResult</c>。
/// </summary>
public enum SeatState : byte
{
    /// <summary>真人在线。</summary>
    Online = 0,

    /// <summary>真人断线，宽限期内等待重连；到期转 <see cref="Bot"/>。</summary>
    Grace = 1,

    /// <summary>Bot 托管。</summary>
    Bot = 2,

    /// <summary>不可恢复：整场结束、会话销毁、未开局被踢或主动退出。</summary>
    Offline = 3,
}

/// <summary>座位状态快照。</summary>
/// <param name="Seat">座位号 0–3。</param>
/// <param name="State">当前状态。</param>
/// <param name="BotDriven">该座请求是否由 Bot 决策（初始非真人座与 <see cref="GameSession.TakeoverByBot"/> 后为 true）。</param>
/// <param name="GraceDeadlineTick">宽限截止 tick；<see cref="SeatState.Grace"/> 之外为 0。</param>
public readonly record struct SeatStatus(byte Seat, SeatState State, bool BotDriven, long GraceDeadlineTick);

/// <summary>
/// 会话的座位扩展面：真人集合、逐座状态与按视角取流。状态只在会话线程读写，方法只改座位状态并产 <c>SeatStateChanged</c>，
/// 不改局面、不推进 tick、不碰 Bot 队列（托管交还时序归 T-3）。
/// </summary>
public sealed partial class GameSession
{
    /// <summary>逐座真人标记，构造时由配置解析并校验。</summary>
    private readonly bool[] _humanSeats = new bool[GameState.PlayerCount];

    /// <summary>重连挂起子态：只由 <see cref="BeginReconnect"/> 置位、<see cref="ResumeSeat"/> 清除，不新增座位状态取值。</summary>
    private readonly bool[] _reconnectPending = new bool[GameState.PlayerCount];

    /// <summary>逐座状态，下标即座位号；<see cref="Seats"/> 是它的只读视图。</summary>
    private readonly SeatStatus[] _seatStates = new SeatStatus[GameState.PlayerCount];

    /// <summary>
    /// 四座当前状态快照，下标即座位号；初值为真人 <see cref="SeatState.Online"/>、其余 <see cref="SeatState.Bot"/>。
    /// 视图随状态方法更新，元素是值快照。
    /// </summary>
    public IReadOnlyList<SeatStatus> Seats { get; }

    /// <summary>读取某座当前状态。</summary>
    /// <param name="seat">座位 0–3。</param>
    /// <returns>该座当前状态。</returns>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="seat"/> 不在 0–3。</exception>
    public SeatState GetSeatState(byte seat)
    {
        RequireSeat(seat);
        return _seatStates[seat].State;
    }

    /// <summary>
    /// 按观察视角取流：0–3 取该座座位流，255 取全景流；观战流不经本入口（用 <see cref="Streams"/> 的 <c>ForSpectator()</c>）。
    /// </summary>
    /// <param name="viewerSeat">观察座位 0–3，或 255 表示全景。</param>
    /// <returns>与该视角可见性一致的流实例；同一视角恒返回同一实例。</returns>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="viewerSeat"/> 不在 0–3 且不等于 255。</exception>
    public ISessionStream GetStream(byte viewerSeat)
    {
        if (viewerSeat < GameState.PlayerCount)
        {
            return Streams.ForSeat(viewerSeat);
        }

        if (viewerSeat == FullViewSeat)
        {
            return Streams.ForPanorama();
        }

        throw new ArgumentOutOfRangeException(nameof(viewerSeat), viewerSeat, "观察座位必须是 0–3 或 255。");
    }

    /// <summary>
    /// 标记某座断线：状态置 <see cref="SeatState.Grace"/>，宽限截止为当前 tick 加 <paramref name="graceTicks"/>。
    /// 已在宽限/Bot 的同座重复调用是自环：不延长截止、不重复产事件。
    /// </summary>
    /// <param name="seat">座位 0–3。</param>
    /// <param name="graceTicks">宽限 tick 数，至少 1；宿主取 <see cref="SessionConfig.GraceTicks"/>。</param>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="seat"/> 不在 0–3，或 <paramref name="graceTicks"/> 小于 1。</exception>
    public void SetSeatOffline(byte seat, int graceTicks)
    {
        RequireSeat(seat);
        if (graceTicks < 1)
        {
            throw new ArgumentOutOfRangeException(nameof(graceTicks), graceTicks, "宽限 tick 至少为 1。");
        }

        if (_seatStates[seat].State != SeatState.Online)
        {
            return;
        }

        UpdateSeat(seat, SeatState.Grace, botDriven: _seatStates[seat].BotDriven, graceDeadlineTick: _tick + graceTicks);
    }

    /// <summary>
    /// 真人回到该座：仅对 <see cref="SeatState.Grace"/> / <see cref="SeatState.Bot"/> 生效；
    /// 状态置 <see cref="SeatState.Online"/>、清宽限截止与重连挂起子态、撤掉该座所有未到期 Bot 提交，
    /// 并把该座当前未结算请求的截止 tick 重置为完整时长（<c>Discard</c>/<c>Win</c> 用 <c>TurnTimeoutTicks</c>，
    /// 响应窗口与抢杠用 <c>ResponseTimeoutTicks</c>），同 <c>requestId</c> 重发 <c>RequestOpened</c>（T-3 §3/C5）。
    /// 已在 <see cref="SeatState.Online"/> 或终态 <see cref="SeatState.Offline"/> 时无副作用、不产事件。
    /// </summary>
    /// <param name="seat">座位 0–3。</param>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="seat"/> 不在 0–3。</exception>
    public void ResumeSeat(byte seat)
    {
        RequireSeat(seat);
        SeatState current = _seatStates[seat].State;
        if (current == SeatState.Offline)
        {
            return;
        }

        _reconnectPending[seat] = false;
        if (current == SeatState.Online)
        {
            return;
        }

        RemovePendingBotSubmissions(seat);
        if (_started && !_gameOver)
        {
            long turnDeadline = _tick + _config.TurnTimeoutTicks;
            long responseDeadline = _tick + _config.ResponseTimeoutTicks;
            IReadOnlyList<PendingRequest> reset = _requests.ResetSeatDeadlines(seat, turnDeadline, responseDeadline);
            foreach (PendingRequest request in reset)
            {
                _events.EmitRequestOpened(_tick, NarrowResponseAllowed(request));
            }
        }

        UpdateSeat(seat, SeatState.Online, botDriven: false, graceDeadlineTick: 0);
    }

    /// <summary>
    /// 把处于宽限期的座位交给 Bot：仅 <see cref="SeatState.Grace"/> → <see cref="SeatState.Bot"/> 生效（T-3 §1 转移表）；
    /// 状态置 <see cref="SeatState.Bot"/>、清宽限截止与挂起子态，并为该座当前已开放且未应答的请求按 Bot 延迟入队。
    /// 其他状态（Online/Bot/Offline）调用为无副作用自环，不产事件。
    /// </summary>
    /// <param name="seat">座位 0–3。</param>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="seat"/> 不在 0–3。</exception>
    public void TakeoverByBot(byte seat)
    {
        RequireSeat(seat);
        TakeoverByBotCore(seat, _tick);
    }

    /// <summary>
    /// 挂起重连：置该座的重连挂起子态（宽限扫描跳过该座），不改 <see cref="SeatState"/>、不产事件。
    /// 在带 token 的 Hello 之后、Welcome 之前由宿主调用；重复调用是幂等 no-op。
    /// </summary>
    /// <param name="seat">座位 0–3。</param>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="seat"/> 不在 0–3。</exception>
    public void BeginReconnect(byte seat)
    {
        RequireSeat(seat);
        if (_seatStates[seat].State == SeatState.Offline)
        {
            return;
        }

        _reconnectPending[seat] = true;
    }

    /// <summary>
    /// 重连在 <see cref="ResumeSeat"/> 前中断：清除重连挂起子态，保持原 <see cref="SeatState.Grace"/>
    /// 与原剩余宽限截止不变，不产事件（T-3 §1 转移表第 6 行）。
    /// </summary>
    /// <param name="seat">座位 0–3。</param>
    internal void CancelReconnect(byte seat)
    {
        RequireSeat(seat);
        _reconnectPending[seat] = false;
    }

    /// <summary>读取指定座位是否处于重连挂起子态（供宿主与测试核对）。</summary>
    /// <param name="seat">座位 0–3。</param>
    internal bool IsReconnectPending(byte seat)
    {
        RequireSeat(seat);
        return _reconnectPending[seat];
    }

    /// <summary>
    /// 将指定座位置为不可恢复的 <see cref="SeatState.Offline"/>（主动退出、未开局被踢、会话销毁等，T-3 §1/C2）；
    /// 撤掉该座未到期 Bot 提交并 emit <c>SeatStateChanged(3)</c>；已在 Offline 时不重复 emit。
    /// </summary>
    /// <param name="seat">座位 0–3。</param>
    internal void MarkSeatTerminalOffline(byte seat)
    {
        RequireSeat(seat);
        MarkSeatTerminalOfflineCore(seat, _tick);
    }

    /// <summary>
    /// <c>Step(tick)</c> 最前调用（先于 <c>ProcessBotQueue</c> 与调度器，T-3 §3/C3）：
    /// 扫描所有 <see cref="SeatState.Grace"/> 座位，未挂起重连且 <c>tick &gt;= graceDeadlineTick</c> 时当 tick 接管为 Bot。
    /// </summary>
    /// <param name="tick">本次逻辑 tick。</param>
    private void ScanGraceDeadlines(long tick)
    {
        for (byte seat = 0; seat < GameState.PlayerCount; seat++)
        {
            SeatStatus status = _seatStates[seat];
            if (status.State == SeatState.Grace && !_reconnectPending[seat] && tick >= status.GraceDeadlineTick)
            {
                TakeoverByBotCore(seat, tick);
            }
        }
    }

    /// <summary>终局点将全部非 Offline 座位置为 Offline、清空 Bot 队列并 emit <c>SeatStateChanged(3)</c>。</summary>
    /// <param name="eventTick">事件 tick。</param>
    private void MarkAllSeatsOffline(long eventTick)
    {
        _botQueue.Clear();
        for (byte seat = 0; seat < GameState.PlayerCount; seat++)
        {
            MarkSeatTerminalOfflineCore(seat, eventTick);
        }
    }

    private void TakeoverByBotCore(byte seat, long eventTick)
    {
        if (_seatStates[seat].State != SeatState.Grace)
        {
            return;
        }

        _reconnectPending[seat] = false;
        UpdateSeat(seat, SeatState.Bot, botDriven: true, graceDeadlineTick: 0, eventTick);
        if (_started && !_gameOver)
        {
            EnqueueOpenRequestsForBot(seat, eventTick);
        }
    }

    private void MarkSeatTerminalOfflineCore(byte seat, long eventTick)
    {
        if (_seatStates[seat].State == SeatState.Offline)
        {
            return;
        }

        _reconnectPending[seat] = false;
        RemovePendingBotSubmissions(seat);
        UpdateSeat(seat, SeatState.Offline, botDriven: false, graceDeadlineTick: 0, eventTick);
    }

    /// <summary>为刚被 Bot 接管的座位补入队所有当前未应答的开放请求。</summary>
    private void EnqueueOpenRequestsForBot(byte seat, long eventTick)
    {
        IReadOnlyList<PendingRequest> open = _requests.GetOpenUnansweredForSeat(seat);
        foreach (PendingRequest request in open)
        {
            if (_answeredRequestIds.Contains(request.RequestId) || HasBotSubmission(request.RequestId))
            {
                continue;
            }

            _botQueue.Add(new BotSubmission(request.RequestId, eventTick + _botDelayTicks, seat));
        }
    }

    private bool HasBotSubmission(long requestId)
    {
        foreach (BotSubmission submission in _botQueue)
        {
            if (submission.RequestId == requestId)
            {
                return true;
            }
        }

        return false;
    }

    private void RemovePendingBotSubmissions(byte seat)
    {
        for (int index = _botQueue.Count - 1; index >= 0; index--)
        {
            if (_botQueue[index].Seat == seat)
            {
                _botQueue.RemoveAt(index);
            }
        }
    }

    /// <summary>按配置解析出的真人座位初始化四座状态；真人 Online、其余 Bot，宽限截止为 0。</summary>
    private void InitializeSeats()
    {
        for (byte seat = 0; seat < GameState.PlayerCount; seat++)
        {
            bool human = _humanSeats[seat];
            _seatStates[seat] = new SeatStatus(
                seat,
                human ? SeatState.Online : SeatState.Bot,
                BotDriven: !human,
                GraceDeadlineTick: 0);
        }
    }

    /// <summary>写入座位状态；状态取值发生变化时产一条 <c>SeatStateChanged</c>，同态自环不产事件。</summary>
    private void UpdateSeat(byte seat, SeatState state, bool botDriven, long graceDeadlineTick) =>
        UpdateSeat(seat, state, botDriven, graceDeadlineTick, _tick);

    private void UpdateSeat(byte seat, SeatState state, bool botDriven, long graceDeadlineTick, long eventTick)
    {
        SeatState previous = _seatStates[seat].State;
        _seatStates[seat] = new SeatStatus(seat, state, botDriven, graceDeadlineTick);
        if (previous != state)
        {
            _events.EmitSeatStateChanged(eventTick, seat, (byte)state);
        }
    }

    /// <summary>座位越界断言：合法范围 0–3。</summary>
    private static void RequireSeat(byte seat)
    {
        if (seat >= GameState.PlayerCount)
        {
            throw new ArgumentOutOfRangeException(nameof(seat), seat, "座位必须在 0–3。");
        }
    }
}
