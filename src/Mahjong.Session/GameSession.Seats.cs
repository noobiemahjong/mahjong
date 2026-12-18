using Mahjong.Core.Rules;
using Mahjong.Session.Sync;

namespace Mahjong.Session;

/// <summary>
/// 座位状态编码：0–3。数值与同步原语 <see cref="SeatControlPayload"/>（<see cref="SeatControlKind.SeatState"/>）
/// 及宿主 <c>Sync kind 2</c> 同值。状态只决定该座决策代理，不写 <see cref="GameState"/>、不进 <c>RoundResult</c>。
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
/// <param name="BotDriven">该座是否由 Bot 决策（初始非真人座与 <see cref="GameSession.TakeoverByBot"/> 后为 true）。</param>
/// <param name="GraceDeadlineTick">宽限截止 tick；<see cref="SeatState.Grace"/> 之外为 0。</param>
public readonly record struct SeatStatus(byte Seat, SeatState State, bool BotDriven, long GraceDeadlineTick);

/// <summary>
/// 同构会话的座位状态机与托管切换：完整维护 Online / Grace / Bot / Offline，
/// 宽限到期切 <see cref="BotPlayerProxy"/> 并通过 <see cref="ISyncChannel.PublishSeatState"/> 发布状态，
/// <see cref="ResumeSeat"/> 切回原代理并重置当前未决决策 deadline。
/// </summary>
public sealed partial class GameSession
{
    private readonly bool[] _humanSeats = new bool[GameState.PlayerCount];
    private readonly bool[] _reconnectPending = new bool[GameState.PlayerCount];
    private readonly SeatStatus[] _seatStates = new SeatStatus[GameState.PlayerCount];

    /// <summary>四座当前状态快照，下标即座位号。</summary>
    public IReadOnlyList<SeatStatus> Seats { get; }

    /// <summary>读取指定座位当前状态。</summary>
    public SeatState GetSeatState(byte seat)
    {
        RequireSeat(seat);
        return _seatStates[seat].State;
    }

    /// <summary>
    /// 标记指定座位断线进入 <see cref="SeatState.Grace"/>，宽限截止为当前 tick 加 <paramref name="graceTicks"/>。
    /// 非 Online 状态调用为无副作用自环。
    /// </summary>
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
    /// 真人回到座位：仅对 <see cref="SeatState.Grace"/> / <see cref="SeatState.Bot"/> 生效；
    /// 切回原代理、清宽限截止与重连挂起子态、重置当前未决决策的 deadline，并发布 <see cref="SeatState.Online"/>。
    /// </summary>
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

        bool wasBotProxy = !ReferenceEquals(_activeProxies[seat], _originalProxies[seat]);
        if (_activeDecision is ActiveDecisionState active && active.IsPendingForSeat(seat))
        {
            long newDeadline = active.Context.Kind == DecisionKind.TurnAction
                ? _tick + _config.TurnTimeoutTicks
                : _tick + _config.ResponseTimeoutTicks;

            if (wasBotProxy)
            {
                _activeProxies[seat].EndDecision(active.Context.DecisionId);
                _activeProxies[seat] = _originalProxies[seat];
            }

            active.ResetDeadline(newDeadline);
            DecisionContext updated = active.Context;
            _activeProxies[seat].BeginDecision(in updated, _state, _verifier);
        }
        else if (wasBotProxy)
        {
            _activeProxies[seat] = _originalProxies[seat];
        }

        UpdateSeat(seat, SeatState.Online, botDriven: false, graceDeadlineTick: 0);
    }

    /// <summary>将处于 <see cref="SeatState.Grace"/> 的座位交由 <see cref="BotPlayerProxy"/> 接管。</summary>
    public void TakeoverByBot(byte seat)
    {
        RequireSeat(seat);
        TakeoverByBotCore(seat, _tick);
    }

    /// <summary>置重连挂起子态（宽限扫描跳过该座），不改座位状态、不发布同步原语。</summary>
    public void BeginReconnect(byte seat)
    {
        RequireSeat(seat);
        if (_seatStates[seat].State == SeatState.Offline)
        {
            return;
        }

        _reconnectPending[seat] = true;
    }

    /// <summary>取消重连挂起子态，保留原宽限状态与截止 tick。</summary>
    internal void CancelReconnect(byte seat)
    {
        RequireSeat(seat);
        _reconnectPending[seat] = false;
    }

    /// <summary>查询指定座位是否处于重连挂起子态。</summary>
    internal bool IsReconnectPending(byte seat)
    {
        RequireSeat(seat);
        return _reconnectPending[seat];
    }

    /// <summary>将指定座位置为不可恢复的 <see cref="SeatState.Offline"/>。</summary>
    internal void MarkSeatTerminalOffline(byte seat)
    {
        RequireSeat(seat);
        MarkSeatTerminalOfflineCore(seat);
    }

    private void DrainMirrorSeatControls()
    {
        while (_channel.TryDequeueSeatControl(out SeatControlPayload control))
        {
            switch (control.ControlKind)
            {
                case SeatControlKind.UiAttachMode:
                    if (_presentation is DetachablePresentationSink detachable)
                    {
                        detachable.ApplyUiAttachMode((UiAttachMode)control.Value);
                    }

                    break;

                case SeatControlKind.SeatState:
                {
                    RequireSeat(control.Seat);
                    SeatState state = (SeatState)control.Value;
                    _seatStates[control.Seat] = new SeatStatus(
                        control.Seat,
                        state,
                        BotDriven: state == SeatState.Bot,
                        GraceDeadlineTick: 0);
                    _presentation.OnSeatStateChanged(control.Seat, state);
                    break;
                }

                default:
                    throw new ArgumentOutOfRangeException(nameof(control), control.ControlKind, "未定义的 SeatControlKind。");
            }
        }
    }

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

    private void MarkAllSeatsOffline()
    {
        for (byte seat = 0; seat < GameState.PlayerCount; seat++)
        {
            MarkSeatTerminalOfflineCore(seat);
        }
    }

    private void TakeoverByBotCore(byte seat, long takeoverTick)
    {
        if (_seatStates[seat].State != SeatState.Grace)
        {
            return;
        }

        _reconnectPending[seat] = false;
        if (_activeDecision is ActiveDecisionState active && active.IsPendingForSeat(seat))
        {
            _activeProxies[seat].EndDecision(active.Context.DecisionId);
            _activeProxies[seat] = _fallbackBots[seat]!;
            DecisionContext context = active.Context with { StartTick = takeoverTick };
            _activeProxies[seat].BeginDecision(in context, _state, _verifier);
        }
        else
        {
            _activeProxies[seat] = _fallbackBots[seat]!;
        }

        UpdateSeat(seat, SeatState.Bot, botDriven: true, graceDeadlineTick: 0);
    }

    private void MarkSeatTerminalOfflineCore(byte seat)
    {
        if (_seatStates[seat].State == SeatState.Offline)
        {
            return;
        }

        _reconnectPending[seat] = false;
        if (_activeDecision is ActiveDecisionState active && active.IsPendingForSeat(seat))
        {
            _activeProxies[seat].EndDecision(active.Context.DecisionId);
        }

        UpdateSeat(seat, SeatState.Offline, botDriven: false, graceDeadlineTick: 0);
    }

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

    private void UpdateSeat(byte seat, SeatState state, bool botDriven, long graceDeadlineTick)
    {
        SeatState previous = _seatStates[seat].State;
        _seatStates[seat] = new SeatStatus(seat, state, botDriven, graceDeadlineTick);
        if (previous != state && _started)
        {
            _channel.PublishSeatState(seat, state);
            _presentation.OnSeatStateChanged(seat, state);
        }
    }

    private static void RequireSeat(byte seat)
    {
        if (seat >= GameState.PlayerCount)
        {
            throw new ArgumentOutOfRangeException(nameof(seat), seat, "座位必须在 0–3。");
        }
    }
}
