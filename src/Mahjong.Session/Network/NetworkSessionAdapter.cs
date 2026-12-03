using Mahjong.Core.Flow;
using Mahjong.Session.Sync;

namespace Mahjong.Session.Network;

/// <summary>
/// 同构会话命令适配器：命令入站提交前的座位复核、每座 <c>clientSeq</c> 单调校验、
/// 托管/终态拦截与 <c>(seat, decisionId)</c> 幂等表（每座最近 256 条 FIFO，超限淘汰最旧），
/// 通过校验的命令投递至对应座位的 <see cref="RemotePlayerProxy"/>；对已被隐式自动 Pass 结案的迟到包幂等丢弃、不断连。
/// 幂等表与 <c>lastAcceptedClientSeq</c> 断线不清空（重连可去重与续发），<c>Offline</c>/<c>GameEnded</c> 时清桶。
/// </summary>
public sealed class NetworkSessionAdapter
{
    /// <summary>每座幂等表容量上限：超限淘汰最早进入该座桶的 <c>decisionId</c>。</summary>
    internal const int MaxIdempotencyEntriesPerSeat = 256;

    private readonly IsomorphicGameSession _session;
    private readonly SeatDirectory _seats;
    private readonly SpectatorDirectory _spectators;
    private readonly Func<long> _nextConnectionId;
    private readonly Action<string>? _log;
    private readonly Dictionary<long, SubmitResult>[] _buckets = new Dictionary<long, SubmitResult>[SeatDirectory.SeatCount];
    private readonly Queue<long>[] _bucketOrder = new Queue<long>[SeatDirectory.SeatCount];
    private readonly long[] _lastAcceptedClientSeq = new long[SeatDirectory.SeatCount];

    /// <summary>创建适配器。</summary>
    /// <param name="session">大厅开局后创建并启动的同构权威会话。</param>
    /// <param name="seats">四座绑定表；用于复核命令座位是否仍有有效绑定。</param>
    /// <param name="spectators">观战槽位目录；座位 255 的连接不参与命令。</param>
    /// <param name="nextConnectionId">宿主连接号源（<c>TcpSessionHost.NextConnectionId</c>），用于校验绑定号已分配。</param>
    /// <exception cref="ArgumentNullException">任一参数为 null。</exception>
    public NetworkSessionAdapter(
        IsomorphicGameSession session,
        SeatDirectory seats,
        SpectatorDirectory spectators,
        Func<long> nextConnectionId)
        : this(session, seats, spectators, nextConnectionId, log: null)
    {
    }

    internal NetworkSessionAdapter(
        IsomorphicGameSession session,
        SeatDirectory seats,
        SpectatorDirectory spectators,
        Func<long> nextConnectionId,
        Action<string>? log)
    {
        ArgumentNullException.ThrowIfNull(session);
        ArgumentNullException.ThrowIfNull(seats);
        ArgumentNullException.ThrowIfNull(spectators);
        ArgumentNullException.ThrowIfNull(nextConnectionId);
        _session = session;
        _seats = seats;
        _spectators = spectators;
        _nextConnectionId = nextConnectionId;
        _log = log;
        for (int seat = 0; seat < SeatDirectory.SeatCount; seat++)
        {
            _buckets[seat] = [];
            _bucketOrder[seat] = new Queue<long>();
            _lastAcceptedClientSeq[seat] = -1;
        }
    }

    /// <summary>观战目录；观战连接收到 Command 时由宿主断开（不属于座位命令路径）。</summary>
    internal SpectatorDirectory Spectators => _spectators;

    /// <summary>读取指定座位的已接受最大 <c>clientSeq</c>；尚未接受过命令为 -1。</summary>
    internal long GetLastAcceptedClientSeq(byte seat) => _lastAcceptedClientSeq[seat];

    /// <summary>读取指定座位的幂等表条目数。</summary>
    internal int GetBucketCount(byte seat) => _buckets[seat].Count;

    /// <summary>清空指定座位的幂等桶（<c>Offline</c> 时调用，断线进 <c>Grace</c> 不清）。</summary>
    internal void ClearSeatBucket(byte seat)
    {
        if (seat >= SeatDirectory.SeatCount)
        {
            return;
        }

        _buckets[seat].Clear();
        _bucketOrder[seat].Clear();
    }

    /// <summary>清空全部四座幂等桶（终局/会话销毁时调用）。</summary>
    internal void ClearAllBuckets()
    {
        for (byte seat = 0; seat < SeatDirectory.SeatCount; seat++)
        {
            ClearSeatBucket(seat);
        }
    }

    /// <summary>
    /// 复核座位绑定、符号、幂等表、单调 <c>clientSeq</c> 与座位托管状态后，将命令投递给对应座位的
    /// <see cref="RemotePlayerProxy"/>；<c>decisionId &gt; 0</c> 的已接受命令重复提交只返回上次结果、不重复入队。
    /// 对已被服务端隐式自动 Pass 或仲裁结案的迟到包返回业务拒绝（<c>Accepted = false</c>），不断开连接。
    /// </summary>
    /// <param name="command">命令；<see cref="GameCommand.RequestId"/> 承载 <c>decisionId</c>。</param>
    /// <returns>提交结果；未通过复核或迟到结案时 <c>Accepted = false</c> 且 <c>Reason</c> 非空。</returns>
    public SubmitResult Submit(in GameCommand command)
    {
        if (command.Seat >= SeatDirectory.SeatCount)
        {
            return Reject("seat-not-bound");
        }

        long decisionId = command.RequestId;
        if (decisionId < 0)
        {
            return Reject("decision-id-negative");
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

        byte seat = command.Seat;
        Dictionary<long, SubmitResult> bucket = _buckets[seat];

        // 幂等优先命中：重复 (seat, decisionId>0) 无论重发是否复用旧 clientSeq，都直接回缓存结果、零重复投递。
        if (decisionId > 0 && bucket.TryGetValue(decisionId, out SubmitResult prior))
        {
            if (command.Seq > _lastAcceptedClientSeq[seat])
            {
                _lastAcceptedClientSeq[seat] = command.Seq;
            }

            return prior;
        }

        // clientSeq 单调校验：重连不清零，<= lastAcceptedClientSeq 的新命令丢弃并记日志。
        if (command.Seq <= _lastAcceptedClientSeq[seat])
        {
            _log?.Invoke($"session-adapter: dropped non-monotonic command seat={seat} clientSeq={command.Seq} last={_lastAcceptedClientSeq[seat]}");
            return Reject("client-seq-out-of-order");
        }

        // 托管期与终态座位不接受人类提交。
        SeatState seatState = _session.GetSeatState(seat);
        if (seatState is SeatState.Bot or SeatState.Offline)
        {
            _log?.Invoke($"session-adapter: dropped command for {seatState} seat={seat} decisionId={decisionId}");
            return Reject(seatState == SeatState.Bot ? "seat-bot-taken-over" : "seat-offline");
        }

        if (_session.GetActiveProxy(seat) is not RemotePlayerProxy remoteProxy)
        {
            _log?.Invoke($"session-adapter: seat {seat} active proxy is not RemotePlayerProxy");
            return Reject("seat-not-remote");
        }

        if (!remoteProxy.EnqueueRemoteCommand(in command))
        {
            string reason = decisionId > 0 && decisionId <= _session.CurrentDecisionId
                ? "decision-already-settled"
                : "decision-not-active";
            _log?.Invoke($"session-adapter: dropped late/inactive command seat={seat} decisionId={decisionId} reason={reason}");
            return new SubmitResult(false, reason, decisionId);
        }

        SubmitResult accepted = new(true, null, decisionId);
        _lastAcceptedClientSeq[seat] = command.Seq;
        if (decisionId > 0)
        {
            RecordIdempotentResult(seat, decisionId, accepted);
        }

        return accepted;
    }

    private void RecordIdempotentResult(byte seat, long decisionId, SubmitResult result)
    {
        Dictionary<long, SubmitResult> bucket = _buckets[seat];
        Queue<long> order = _bucketOrder[seat];
        if (!bucket.ContainsKey(decisionId))
        {
            order.Enqueue(decisionId);
        }

        bucket[decisionId] = result;
        while (order.Count > MaxIdempotencyEntriesPerSeat)
        {
            long oldest = order.Dequeue();
            bucket.Remove(oldest);
        }
    }

    private static SubmitResult Reject(string reason) => new(false, reason, 0);
}
