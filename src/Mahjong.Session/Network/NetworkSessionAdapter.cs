using Mahjong.Core.Flow;

namespace Mahjong.Session.Network;

/// <summary>
/// 会话命令适配器：命令入站（U5）提交前的座位复核与 <c>(seat, requestId)</c> 幂等表，
/// 唯一签名 <see cref="Submit(in GameCommand)"/>（T-2 §1、D-M2-24/S8）。
/// 座位未绑定、token 换绑后的陈旧连接、观战（座位 255）与越界座位一律拒绝；宿主据拒绝关连接。
/// </summary>
public sealed class NetworkSessionAdapter
{
    private readonly GameSession _session;
    private readonly SeatDirectory _seats;
    private readonly SpectatorDirectory _spectators;
    private readonly Func<long> _nextConnectionId;
    private readonly Dictionary<(byte Seat, long RequestId), SubmitResult> _applied = [];

    /// <summary>创建适配器。</summary>
    /// <param name="session">大厅开局后创建并启动的会话。</param>
    /// <param name="seats">四座绑定表；用于复核命令座位是否仍有有效绑定。</param>
    /// <param name="spectators">观战槽位目录；座位 255 的连接不参与命令。</param>
    /// <param name="nextConnectionId">宿主连接号源（<c>TcpSessionHost.NextConnectionId</c>），用于校验绑定号已分配。</param>
    /// <exception cref="ArgumentNullException">任一参数为 null。</exception>
    public NetworkSessionAdapter(
        GameSession session,
        SeatDirectory seats,
        SpectatorDirectory spectators,
        Func<long> nextConnectionId)
    {
        ArgumentNullException.ThrowIfNull(session);
        ArgumentNullException.ThrowIfNull(seats);
        ArgumentNullException.ThrowIfNull(spectators);
        ArgumentNullException.ThrowIfNull(nextConnectionId);
        _session = session;
        _seats = seats;
        _spectators = spectators;
        _nextConnectionId = nextConnectionId;
    }

    /// <summary>观战目录；观战连接收到 Command 时由宿主断开（不属于座位命令路径）。</summary>
    internal SpectatorDirectory Spectators => _spectators;

    /// <summary>
    /// 复核座位绑定与符号后提交会话；<c>requestId &gt; 0</c> 的已接受命令重复提交只返回上次结果。
    /// </summary>
    /// <param name="command">命令；<c>ReceivedTick</c> 由调用方取当前会话 tick。</param>
    /// <returns>会话的提交结果；未通过复核时 <c>Accepted = false</c> 且 <c>Reason</c> 非空。</returns>
    public SubmitResult Submit(in GameCommand command)
    {
        if (command.Seat >= SeatDirectory.SeatCount)
        {
            return Reject("seat-not-bound");
        }

        if (command.RequestId < 0)
        {
            return Reject("request-id-negative");
        }

        if (command.Seq < 0)
        {
            return Reject("client-seq-negative");
        }

        if (!_seats.TryGet(command.Seat, out SeatConnectionRef reference)
            || reference.ConnectionId <= 0
            || reference.ConnectionId >= _nextConnectionId())
        {
            return Reject("seat-not-bound");
        }

        if (command.RequestId > 0 && _applied.TryGetValue((command.Seat, command.RequestId), out SubmitResult prior))
        {
            return prior;
        }

        SubmitResult result = _session.Submit(command);
        if (command.RequestId > 0 && result.Accepted)
        {
            _applied[(command.Seat, command.RequestId)] = result;
        }

        return result;
    }

    private static SubmitResult Reject(string reason) => new(false, reason, 0);
}
