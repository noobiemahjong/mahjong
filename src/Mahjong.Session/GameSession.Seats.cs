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
    /// 真人回到该座：状态置 <see cref="SeatState.Online"/>、清宽限截止与重连挂起子态；已在同座 Online 时不重复产事件。
    /// 本方法只改座位状态，撤未到期 Bot 提交与请求 deadline 重置归 T-3。
    /// </summary>
    /// <param name="seat">座位 0–3。</param>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="seat"/> 不在 0–3。</exception>
    public void ResumeSeat(byte seat)
    {
        RequireSeat(seat);
        if (_seatStates[seat].State == SeatState.Offline)
        {
            return;
        }

        _reconnectPending[seat] = false;
        UpdateSeat(seat, SeatState.Online, botDriven: false, graceDeadlineTick: 0);
    }

    /// <summary>
    /// 把某座交给 Bot：状态置 <see cref="SeatState.Bot"/>、清宽限截止；已在同座 Bot 或已 Offline 时不重复产事件。
    /// </summary>
    /// <param name="seat">座位 0–3。</param>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="seat"/> 不在 0–3。</exception>
    public void TakeoverByBot(byte seat)
    {
        RequireSeat(seat);
        if (_seatStates[seat].State == SeatState.Offline)
        {
            return;
        }

        UpdateSeat(seat, SeatState.Bot, botDriven: true, graceDeadlineTick: 0);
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
    private void UpdateSeat(byte seat, SeatState state, bool botDriven, long graceDeadlineTick)
    {
        SeatState previous = _seatStates[seat].State;
        _seatStates[seat] = new SeatStatus(seat, state, botDriven, graceDeadlineTick);
        if (previous != state)
        {
            _events.EmitSeatStateChanged(_tick, seat, (byte)state);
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
