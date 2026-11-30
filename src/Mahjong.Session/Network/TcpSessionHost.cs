using System.Buffers;
using System.Buffers.Binary;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Threading.Channels;
using Mahjong.Core.Protocol;
using Mahjong.Session.Stream;

namespace Mahjong.Session.Network;

/// <summary>
/// 房主内的 TCP 会话宿主：接受连接、每连接一读一写任务、以有界队列把入站帧送到宿主线程，
/// 在宿主线程上依次排空入站、推进一步会话、下发 Batch/Sync、判定心跳（T-2 §4）。
/// 会话推进、连接表与连接号只在 <see cref="Pump"/> 所在线程读写；I/O 任务只碰 socket 与队列。
/// 分段：握手/大厅接线由 U4 补，入站命令与 Batch/Ack/心跳接线由 U5 补，本文件只定结构与调用位置（S3）。
/// </summary>
public sealed partial class TcpSessionHost : IAsyncDisposable
{
    /// <summary>宿主线程名：会话唯一推进线程（T-2 §4）。</summary>
    internal const string HostThreadName = "lan-session-host";

    /// <summary>每连接入站队列容量；满时读任务等待（背压，T-2 §4）。</summary>
    internal const int InboundCapacity = 256;

    /// <summary>每连接出站队列容量；满即断开该连接（T-2 §4）。</summary>
    internal const int OutboundCapacity = 64;

    /// <summary>关闭连接时等待写任务排空的毫秒上限（T-2 §4）。</summary>
    internal const int WriteDrainMilliseconds = 1000;

    /// <summary>关闭连接时 join 读任务的毫秒上限（T-2 §4：等写 ≤1s → join → Close）。</summary>
    internal const int ReadJoinMilliseconds = 1000;

    /// <summary>会话模板未给 tick 率时的默认值（protocol §3：10Hz）。</summary>
    internal const int DefaultTickRate = 10;

    /// <summary>连接未绑定座位（观战、未加入）时的 <c>Seat</c> 取值。</summary>
    internal const byte UnboundSeat = byte.MaxValue;

    /// <summary>停止宿主时等待宿主线程与接受任务退出的毫秒上限（T-2 §4）。</summary>
    private const int StopJoinMilliseconds = 5000;

    private readonly TcpSessionHostOptions _options;
    private readonly TimeProvider _clock;
    private readonly Action<string> _log;
    private readonly TcpTransport _transport;
    private readonly CancellationTokenSource _lifetime = new();
    private readonly CancellationTokenSource _acceptCts = new();
    private readonly object _stopGate = new();
    private readonly ManualResetEventSlim _tickGate = new(false);
    private readonly Channel<HostRequest> _requests = Channel.CreateUnbounded<HostRequest>(
        new UnboundedChannelOptions { SingleReader = true, SingleWriter = false });
    private readonly Dictionary<long, HostedConnection> _connections = [];
    private readonly List<HostedConnection> _pumpScratch = [];
    private GameSession? _session;
    private SessionConfig? _sessionConfig;
    private Thread? _pumpThread;
    private Task? _acceptTask;
    private long _nextConnectionId = 1;
    private int _port;
    private bool _bound;
    private int _started;
    private int _stopRequested;
    private int _disposed;
    private bool _stopping;
    private bool _stopInProgress;
    private bool _stopCompleted;

    /// <summary>会话模板未给回合超时时的默认值（T-2 §3）。</summary>
    internal const int DefaultTurnTimeoutTicks = 600;

    /// <summary>会话模板未给响应窗口超时时的默认值（T-2 §3）。</summary>
    internal const int DefaultResponseTimeoutTicks = 150;

    /// <summary>开局配置未给宽限时的默认 tick 数（10Hz → 30s，S5）。</summary>
    internal const int DefaultGraceTicks = 300;

    private readonly SeatDirectory _seats;
    private readonly SpectatorDirectory _spectators;
    private readonly LobbyState _lobby;
    private readonly HandshakeProcessor _handshake;
    private readonly CommandIngress _commandIngress = new();
    private readonly HeartbeatMonitor _heartbeat;
    private readonly byte[]?[] _closedSeatTokens = new byte[SeatDirectory.SeatCount][];
    private StreamFrame? _gameEndedFrame;
    private NetworkSessionAdapter? _adapter;
    private int _spectatorLimit;
    private int _omniscientSpectator;
    private int _lobbyState = LobbyStates.Waiting;
    private int _pendingSpectatorLimit = -1;
    private int _pendingOmniscientSpectator = -1;

    /// <summary>
    /// 创建宿主；不绑定、不启动。
    /// </summary>
    /// <param name="options">组装输入：房间、模板、内容与观战参数。</param>
    /// <param name="sessions">会话工厂；大厅 <c>Start</c> 用它创建会话（U4 接线）。</param>
    /// <param name="clock">时间源：只供 Pump 间隔、心跳与握手超时（D-M2-03）。</param>
    /// <param name="log">日志回调；宿主线程与 I/O 任务都会调用，实现需线程安全。</param>
    /// <exception cref="ArgumentNullException">任一参数为 null。</exception>
    public TcpSessionHost(TcpSessionHostOptions options, ISessionHostFactory sessions, TimeProvider clock, Action<string> log)
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(sessions);
        ArgumentNullException.ThrowIfNull(clock);
        ArgumentNullException.ThrowIfNull(log);
        _options = options;
        _clock = clock;
        _log = log;
        _transport = new TcpTransport();
        Sessions = sessions;
        _session = null;

        // U4 接线：目录只记录连接号，取号仍由 Pump 的 AllocateConnectionId 单源分配（D-M2-43）。
        _seats = new SeatDirectory();
        _spectators = new SpectatorDirectory(options.SpectatorLimit);
        _lobby = new LobbyState();
        _handshake = new HandshakeProcessor(_seats, _spectators);
        _heartbeat = new HeartbeatMonitor(clock);
        _spectatorLimit = options.SpectatorLimit;
        _omniscientSpectator = options.OmniscientSpectator ? 1 : 0;
    }

    /// <summary>监听端口；<see cref="Bind"/> 之前为 0。<c>Bind(0)</c> 时是系统分配的端口。</summary>
    public int Port => _port;

    /// <summary>下一个将分配的连接号：首个 1、只增；目录只记录、不分配（CR-M2T2-10）。</summary>
    public long NextConnectionId => Volatile.Read(ref _nextConnectionId);

    /// <summary>会话工厂；U4 大厅 <c>Start</c> 用 <c>Sessions.Create(...)</c> 取会话。</summary>
    private ISessionHostFactory Sessions { get; }

    /// <summary>会话实例；由 U4 大厅 <c>Start</c> 创建，未创建时为 null。</summary>
    private GameSession? Session
    {
        get => _session;
        set => _session = value;
    }

    /// <summary>房源模板的 tick 率；未给模板时用 <see cref="DefaultTickRate"/>。</summary>
    private int TickRate => Math.Max(1, _options.Template?.TickRate ?? DefaultTickRate);

    /// <summary>绑定监听端口；端口 0 表示由系统分配（回环测试用）。</summary>
    /// <param name="gamePort">游戏端口 0–65535。</param>
    /// <exception cref="ArgumentOutOfRangeException">端口越界。</exception>
    /// <exception cref="InvalidOperationException">已经绑定过。</exception>
    /// <exception cref="SocketException">端口被占用等绑定失败。</exception>
    public void Bind(int gamePort)
    {
        if (gamePort is < 0 or > 65535)
        {
            throw new ArgumentOutOfRangeException(nameof(gamePort), gamePort, "端口必须在 0–65535；0 表示由系统分配。");
        }

        if (_bound)
        {
            throw new InvalidOperationException("宿主已绑定。");
        }

        _transport.Bind(new IPEndPoint(IPAddress.Any, gamePort));
        if (_transport.LocalEndPoint is IPEndPoint bound)
        {
            _port = bound.Port;
        }

        _bound = true;
    }

    /// <summary>
    /// 启动宿主线程（<c>lan-session-host</c>、后台、间隔 <c>1/TickRate</c>）与接受循环；必须先 <see cref="Bind"/>。
    /// </summary>
    /// <exception cref="InvalidOperationException">未绑定、已启动或已停止。</exception>
    public void Start()
    {
        if (!_bound)
        {
            throw new InvalidOperationException("先调用 Bind 再 Start。");
        }

        if (Volatile.Read(ref _stopRequested) != 0)
        {
            throw new InvalidOperationException("宿主已停止，不能再启动。");
        }

        if (Interlocked.Exchange(ref _started, 1) != 0)
        {
            throw new InvalidOperationException("宿主已启动。");
        }

        CancellationToken token = _acceptCts.Token;
        _acceptTask = Task.Run(() => AcceptLoopAsync(token));
        Thread pumpThread = new(PumpLoop)
        {
            Name = HostThreadName,
            IsBackground = true,
        };
        _pumpThread = pumpThread;
        pumpThread.Start();
    }

    /// <summary>
    /// 推进一拍，顺序固定（T-2 §4）：①排空接受/关闭请求与入站帧（握手、命令处理见
    /// <see cref="PumpHandshake"/>、<see cref="PumpIngress"/>）；②会话推进一步；③逐连接取流新帧下发
    /// （<see cref="PumpOutbound"/>）；④心跳与握手超时（<see cref="PumpHeartbeat"/>）。
    /// 只在宿主线程调用；测试可以不启动线程直接驱动。
    /// </summary>
    public void Pump()
    {
        // ① 排空入站：Accept/Close 请求先于帧，保证新连接在下一拍就能收帧；帧交给 U4/U5 的接线方法。
        DrainRequests();
        DrainInboundFrames();

        // ② 会话推进一步；会话由 U4 大厅 Start 创建，未创建或未启动时跳过。
        StepSession();

        // ③ 逐连接取流新帧、组 Batch/Sync 下发（U5 补齐 PumpOutbound）。
        FlushOutbound();

        // ④ 心跳与握手超时（U5 补齐 PumpHeartbeat）。
        PumpHeartbeat();

        // ⑤ 大厅与目录对账（U4 接线）：GameEnded → Closed、清理已断开连接的座位/观战槽、重发大厅态。
        PumpLobby();
    }

    /// <summary>
    /// 停止宿主（T-2 §4）：停接受（取消接受令牌 → 关监听 socket → 等接受任务）→ 置停止标志 →
    /// 宿主线程收尾逐连接关闭（单连接关闭唯一归口）→ join 宿主线程（≤5s）→ 释放监听 socket。
    /// 已投出但未登记的接受请求在收尾排空时直接关闭；可重复调用，<see cref="DisposeAsync"/> 亦幂等。
    /// </summary>
    public void Stop()
    {
        lock (_stopGate)
        {
            // 重入（日志回调在本线程调 Stop）与跨线程重复调用都直接返回，关闭只执行一次。
            if (_stopInProgress || _stopCompleted)
            {
                return;
            }

            _stopInProgress = true;
            try
            {
                StopCore();
            }
            finally
            {
                _stopInProgress = false;
                _stopCompleted = true;
            }
        }
    }

    /// <summary>停止宿主并释放监听器；可重复调用。</summary>
    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        Stop();
        _tickGate.Dispose();
        _acceptCts.Dispose();
        await _transport.DisposeAsync().ConfigureAwait(false);
    }

    /// <summary>停止的实际顺序；只由 <see cref="Stop"/> 串行执行一次。</summary>
    private void StopCore()
    {
        Volatile.Write(ref _stopRequested, 1);

        // ① 停接受：取消令牌并关监听 socket 让挂起的 Accept 立即返回；等接受任务退出后不再有 Accept 请求入队。
        StopAccepting();

        // ② 置停止标志并唤醒宿主线程；③ 的逐连接关闭由宿主线程收尾执行（D-M2-36）。
        Volatile.Write(ref _stopping, true);
        _tickGate.Set();

        // ④ join 宿主线程：它退出前的 finally 已逐连接关闭（每连接等写 ≤1s + join 读）。
        Thread? pumpThread = _pumpThread;
        bool pumpStopped = true;
        if (pumpThread is not null && pumpThread != Thread.CurrentThread)
        {
            pumpStopped = pumpThread.Join(StopJoinMilliseconds);
            if (!pumpStopped)
            {
                _log($"session-host: pump thread did not stop within {StopJoinMilliseconds}ms");
            }
        }

        // 排空停止窗口内投出的接受请求（未登记、无读写任务）并关闭残留连接；宿主线程未退出时只动请求队列。
        if (pumpStopped)
        {
            ShutdownConnections("host-stopped");

            // O1（T-4 §1 释放三源含 Stop）：宿主线程已退出，逐槽以 HostStopped 释放观战。
            ReleaseSpectators(SpectatorLeaveReason.HostStopped);
        }
        else
        {
            DrainPendingRequests("host-stopped");
        }

        // ⑤ 释放监听 socket（幂等），再回收宿主令牌。
        ReleaseListener();
        CancelLifetime();
        _lifetime.Dispose();
    }

    /// <summary>
    /// 停接受：取消接受令牌、关监听 socket 让挂起的 Accept 立即返回，再等接受任务退出；
    /// 返回后不会再有新的 <see cref="HostRequest.AcceptRequest"/> 入队。可重复调用。
    /// </summary>
    private void StopAccepting()
    {
        try
        {
            _acceptCts.Cancel();
        }
        catch (ObjectDisposedException)
        {
            // 已由 DisposeAsync 释放（宿主线程内联释放的收尾路径），接受循环已无令牌可取消。
        }

        Task? acceptTask = _acceptTask;
        if (acceptTask is not null)
        {
            try
            {
                acceptTask.Wait(StopJoinMilliseconds);
            }
            catch (AggregateException)
            {
                // 接受循环内部已收掉套接字异常；取消退出不构成失败。
            }
        }

        // 接受任务已退出（或超时）后再关监听 socket，避免与接受循环同时 Stop 同一个监听器。
        ReleaseListener();
    }

    /// <summary>关监听 socket；<see cref="TcpTransport.DisposeAsync"/> 幂等且同步完成，可重复调用。</summary>
    private void ReleaseListener() => _transport.DisposeAsync().AsTask().GetAwaiter().GetResult();

    /// <summary>取消宿主令牌；<see cref="Stop"/> 已释放时忽略（宿主线程的异常收尾可能与停止并发）。</summary>
    private void CancelLifetime()
    {
        try
        {
            _lifetime.Cancel();
        }
        catch (ObjectDisposedException)
        {
            // 已由 Stop 释放，没有可取消的对象。
        }
    }

    /// <summary>
    /// 取下一个连接号：首个 1、单调递增；只在宿主线程调用。原子取出旧值（本次分配的号），
    /// 字段前进为「下一个将分配的号」，与 <see cref="NextConnectionId"/> 的 <c>Volatile.Read</c> 配对。
    /// </summary>
    private long AllocateConnectionId() => Interlocked.Increment(ref _nextConnectionId) - 1;

    /// <summary>排空接受/关闭请求；连接表只在这里与 <see cref="CloseConnection"/> 里改。</summary>
    private void DrainRequests()
    {
        while (_requests.Reader.TryRead(out HostRequest request))
        {
            if (request.Kind == HostRequestKind.AcceptRequest)
            {
                if (request.Connection is IConnection accepted)
                {
                    AcceptConnection(accepted);
                }

                continue;
            }

            CloseConnection(request.ConnectionId, request.Reason ?? "closed");
        }
    }

    /// <summary>排空各连接已到的入站帧并逐帧派发。</summary>
    private void DrainInboundFrames()
    {
        FillPumpScratch();
        foreach (HostedConnection connection in _pumpScratch)
        {
            while (connection.Inbound.Reader.TryRead(out InboundFrame frame))
            {
                DispatchInboundFrame(connection, in frame);
            }
        }
    }

    /// <summary>
    /// 按阶段派发一帧：未握手走 <see cref="PumpHandshake"/>，握手后走 <see cref="PumpIngress"/>。
    /// 任何有效帧都刷新 <see cref="HostedConnection.LastFrameTimestamp"/>，供 ④ 的 15s 判死使用。
    /// </summary>
    private void DispatchInboundFrame(HostedConnection connection, in InboundFrame frame)
    {
        connection.LastFrameTimestamp = _clock.GetTimestamp();
        if (!connection.HandshakeComplete)
        {
            PumpHandshake(connection, in frame);
            return;
        }

        PumpIngress(connection, in frame);
    }

    /// <summary>②：会话存在且已启动时推进一步；<c>Step</c> 的 tick 严格递增，并按座位状态变更发双通道 <c>Sync kind 2</c>。</summary>
    private void StepSession()
    {
        if (_session is not { IsStarted: true } session)
        {
            return;
        }

        Span<SeatState> before = stackalloc SeatState[SeatDirectory.SeatCount];
        for (byte seat = 0; seat < SeatDirectory.SeatCount; seat++)
        {
            before[seat] = session.GetSeatState(seat);
        }

        session.Step(session.Tick + 1);

        for (byte seat = 0; seat < SeatDirectory.SeatCount; seat++)
        {
            SeatState after = session.GetSeatState(seat);
            if (before[seat] == after)
            {
                continue;
            }

            if (after == SeatState.Bot)
            {
                _log($"LAN BOT TAKEOVER seat={seat}");
                BroadcastSeatStateSync(seat, SeatState.Bot);
            }
            else if (after == SeatState.Offline)
            {
                _adapter?.ClearSeatBucket(seat);
                BroadcastSeatStateSync(seat, SeatState.Offline);
            }
        }
    }

    /// <summary>③：逐连接取流新帧下发；已关闭的连接跳过。</summary>
    private void FlushOutbound()
    {
        FillPumpScratch();
        foreach (HostedConnection connection in _pumpScratch)
        {
            if (!connection.Closed)
            {
                PumpOutbound(connection);
            }
        }
    }

    /// <summary>把当前连接表拷进复用列表，避免派发中关闭连接时枚举被改。</summary>
    private void FillPumpScratch()
    {
        _pumpScratch.Clear();
        foreach (HostedConnection connection in _connections.Values)
        {
            _pumpScratch.Add(connection);
        }
    }

    /// <summary>
    /// 握手阶段接线点：Hello 解析、拒绝链、Welcome/Reject、座位与观战绑定、
    /// <c>BeginReconnect</c>（token≠0 时在 Welcome 前挂起宽限扫描，T-3 §4）；
    /// 对局已结束后的重连只回 <c>GameEnded</c> 帧，不建流、不重放、不置 Online（T-3 §6/C9）。
    /// </summary>
    private void PumpHandshake(HostedConnection connection, in InboundFrame frame)
    {
        if (_lobby.IsClosed && _gameEndedFrame is { } endedFrame)
        {
            HandleClosedGameHandshake(connection, in frame, endedFrame);
            return;
        }

        HandshakeSettings settings = CurrentHandshakeSettings();
        HandshakeRoomState room = new((byte)Volatile.Read(ref _lobbyState), _session?.Tick ?? 0);
        HandshakeDecision decision = _handshake.Process(connection.Id, frame.Type, frame.Payload, in room, in settings);

        switch (decision.Action)
        {
            case HandshakeAction.Close:
                _requests.Writer.TryWrite(HostRequest.Close(connection.Id, decision.CloseReason ?? "handshake-closed"));
                return;
            case HandshakeAction.Reject:
                if (decision.Frame is { Length: > 0 } rejectFrame)
                {
                    TryEnqueueOutbound(connection, rejectFrame);
                }

                _requests.Writer.TryWrite(HostRequest.Close(connection.Id, $"handshake-reject:{decision.Reason}"));
                return;
            default:
                break;
        }

        if (decision.IsReconnect && _session is { IsStarted: true })
        {
            // token 命中：Hello 后、Welcome 前挂起重连子态，不重判座位/观战满（T-2 §3、T-3 §4、D-M2-18）。
            _session.BeginReconnect(decision.Seat);
            connection.AwaitingResume = true;
        }

        if (decision.Frame is { Length: > 0 } welcomeFrame)
        {
            TryEnqueueOutbound(connection, welcomeFrame);
        }

        connection.Seat = decision.Seat;
        connection.HandshakeComplete = true;

        if (decision.Role == HandshakeRoles.Player)
        {
            _lobby.Join(decision.Seat);
        }

        if (decision.ReplacedConnectionId > 0)
        {
            _requests.Writer.TryWrite(HostRequest.Close(decision.ReplacedConnectionId, "replaced-by-reconnect"));
        }

        if (_lobby.IsWaiting)
        {
            BroadcastLobbyState();
        }
        else if (decision.Role == HandshakeRoles.Spectator && _session is { IsStarted: true } playingSession)
        {
            // T-4 §4/C6：局中观战 Welcome 后直接从 seq 1 全量重放到 snapshotLastSeq，末尾补一次权威大厅态，
            // 后续实时帧（Seq > snapshotLastSeq）同写队列续接，无交错、无缺口、无重复。
            ReplaySpectatorFromSeq1(connection, playingSession);
        }
    }

    private void ReplaySpectatorFromSeq1(HostedConnection connection, GameSession session)
    {
        ISessionStream? stream = StreamFor(session, connection);
        if (stream is null)
        {
            return;
        }

        long snapshotLastSeq = stream.LastSeq;
        IReadOnlyList<StreamFrame> history = stream.GetFramesFrom(1);
        if (!EnqueueBatches(connection, history, snapshotLastSeq))
        {
            return;
        }

        connection.LastSentSeq = snapshotLastSeq;
        EnqueueLobbyStateSync(connection);
    }

    private void EnqueueLobbyStateSync(HostedConnection connection)
    {
        LobbyStatePayload payload = _lobby.Snapshot;
        Span<byte> frame = stackalloc byte[FrameCodec.HeaderBytes + SyncEncoder.KindBytes + LobbyStatePayload.PayloadBytes];
        Span<byte> body = stackalloc byte[LobbyStatePayload.PayloadBytes];
        payload.WriteTo(body);
        int length = SyncEncoder.Write(frame, SyncKinds.Lobby, body);
        TryEnqueueOutbound(connection, frame[..length]);
    }

    /// <summary>
    /// 终局后重连（T-3 §6/C9）：token 命中已结束座位的玩家只回 <c>GameEnded</c> 帧并断开，
    /// 不重复广播 <c>SeatStateChanged(3)</c>、不重放、不置 <c>Online</c>；token 错误回 <c>Reject(5)</c>。
    /// </summary>
    private void HandleClosedGameHandshake(HostedConnection connection, in InboundFrame frame, StreamFrame endedFrame)
    {
        if (frame.Type != FrameTypes.Hello || !HandshakeCodec.TryReadHello(frame.Payload, out HelloMessage hello))
        {
            _requests.Writer.TryWrite(HostRequest.Close(connection.Id, "room-closed"));
            return;
        }

        if (hello.Role != HandshakeRoles.Player || IsAllZeroToken(hello.PlayerToken))
        {
            _requests.Writer.TryWrite(HostRequest.Close(connection.Id, "room-closed"));
            return;
        }

        if (MatchesClosedSeatToken(hello.PlayerToken))
        {
            EnqueueSingleFrameBatch(connection, endedFrame);
            _requests.Writer.TryWrite(HostRequest.Close(connection.Id, "game-ended-reconnect"));
            return;
        }

        Span<byte> reject = stackalloc byte[FrameCodec.HeaderBytes + 1];
        int written = HandshakeCodec.WriteReject(reject, RejectReasons.TokenInvalid);
        TryEnqueueOutbound(connection, reject[..written]);
        _requests.Writer.TryWrite(HostRequest.Close(connection.Id, $"handshake-reject:{RejectReasons.TokenInvalid}"));
    }

    private bool MatchesClosedSeatToken(ReadOnlySpan<byte> token)
    {
        for (int seat = 0; seat < _closedSeatTokens.Length; seat++)
        {
            byte[]? saved = _closedSeatTokens[seat];
            if (saved is not null && CryptographicOperations.FixedTimeEquals(saved, token))
            {
                return true;
            }
        }

        return false;
    }

    private static bool IsAllZeroToken(ReadOnlySpan<byte> token)
    {
        foreach (byte b in token)
        {
            if (b != 0)
            {
                return false;
            }
        }

        return true;
    }

    /// <summary>
    /// ① 入站命令（T-2 §4/§6、C3/C6/C10/C12）：Command 交 <see cref="CommandIngress"/>（先由大厅消费 verb 6/7，
    /// 再复核座位与 <c>(seat, requestId)</c> 幂等后提交），Ack 按 <see cref="AckRules"/> 单调更新或断开，
    /// Ping 回 Pong；方向不符的帧与坏帧投 <see cref="HostRequest.Close"/>。本方法只投关闭请求（D-M2-36）。
    /// </summary>
    private void PumpIngress(HostedConnection connection, in InboundFrame frame)
    {
        // T-4 §5/C5：观战无座位绑定，上行只允许 Ping 与 Ack；Command/Resume/二次 Hello 一律断开并记端点+原因，不 Submit、不回 Reject。
        if (connection.Seat == UnboundSeat && frame.Type is not (FrameTypes.Ping or FrameTypes.Ack))
        {
            _log($"session-host: spectator read-only violation endpoint={connection.Connection.RemoteEndPoint} frameType=0x{frame.Type:X2} reason=spectator-read-only");
            _requests.Writer.TryWrite(HostRequest.Close(connection.Id, "spectator-read-only"));
            return;
        }

        switch (frame.Type)
        {
            case FrameTypes.Command:
                PumpCommand(connection, in frame);
                return;
            case FrameTypes.Ack:
                PumpAck(connection, in frame);
                return;
            case FrameTypes.Ping:
                PumpPing(connection, in frame);
                return;
            case FrameTypes.Resume:
                PumpResume(connection, in frame);
                return;
            case FrameTypes.Pong:
                return;
            default:
                _requests.Writer.TryWrite(HostRequest.Close(connection.Id, "unexpected-frame"));
                return;
        }
    }

    /// <summary>
    /// Resume 帧（T-3 §4/C6/C7）：不发第二次 Welcome，从 <c>GetFramesFrom(1)</c> 全量重放到 <c>snapshotLastSeq</c>
    /// → <c>ResumeSeat</c>（重发重置 deadline 的 <c>RequestOpened</c> 并置 <c>Online</c>）→ 补发重放尾部帧 →
    /// 权威 <c>Sync kind 2 (state=0)</c> → 放行实时帧（<c>Seq &gt; LastSentSeq</c>），无交错/缺口/重复。
    /// </summary>
    private void PumpResume(HostedConnection connection, in InboundFrame frame)
    {
        if (!HandshakeCodec.TryReadResume(frame.Payload, out ResumeMessage resume))
        {
            _requests.Writer.TryWrite(HostRequest.Close(connection.Id, "malformed-resume"));
            return;
        }

        if (connection.Seat >= SeatDirectory.SeatCount
            || !_seats.TryGet(connection.Seat, out SeatConnectionRef bound)
            || bound.ConnectionId != connection.Id
            || !CryptographicOperations.FixedTimeEquals(bound.PlayerToken.Span, resume.PlayerToken))
        {
            Span<byte> reject = stackalloc byte[FrameCodec.HeaderBytes + 1];
            int written = HandshakeCodec.WriteReject(reject, RejectReasons.TokenInvalid);
            TryEnqueueOutbound(connection, reject[..written]);
            _requests.Writer.TryWrite(HostRequest.Close(connection.Id, $"resume-reject:{RejectReasons.TokenInvalid}"));
            return;
        }

        if (_session is not { IsStarted: true } session)
        {
            // 未开局重连：回大厅态，不建 GameSession（T-3 §6）。
            if (_lobby.IsWaiting)
            {
                BroadcastLobbyState();
            }

            return;
        }

        if (session.IsGameOver || session.GetSeatState(connection.Seat) == SeatState.Offline)
        {
            if (_gameEndedFrame is { } endedFrame)
            {
                EnqueueSingleFrameBatch(connection, endedFrame);
            }

            _requests.Writer.TryWrite(HostRequest.Close(connection.Id, "game-ended-reconnect"));
            return;
        }

        if (!connection.AwaitingResume)
        {
            return;
        }

        ISessionStream stream = session.GetStream(connection.Seat);
        long snapshotLastSeq = stream.LastSeq;
        if (resume.LastAckSeq > snapshotLastSeq)
        {
            _log($"session-host: resume lastAckSeq={resume.LastAckSeq} exceeds stream.LastSeq={snapshotLastSeq} seat={connection.Seat}; replaying from 1");
        }

        IReadOnlyList<StreamFrame> history = stream.GetFramesFrom(1);
        if (!EnqueueBatches(connection, history, snapshotLastSeq))
        {
            return;
        }

        connection.LastSentSeq = snapshotLastSeq;

        // 历史排空后交还座位：ResumeSeat 先重发重置 deadline 的 RequestOpened，再 emit SeatStateChanged(0)。
        session.ResumeSeat(connection.Seat);

        IReadOnlyList<StreamFrame> tail = stream.Drain(connection.LastSentSeq);
        if (tail.Count > 0 && !EnqueueBatches(connection, tail, long.MaxValue))
        {
            return;
        }

        // 权威 Sync kind 2 (Online = 0) 紧随重放与 RequestOpened 之后入同一写队列，再放行实时帧。
        EnqueueSeatStateSync(connection, connection.Seat, SeatState.Online);
        connection.AwaitingResume = false;
        BroadcastSeatStateSync(connection.Seat, SeatState.Online, excludeConnectionId: connection.Id);
    }

    /// <summary>
    /// 命令帧：解析/符号/座位/幂等/提交全归 <see cref="CommandIngress"/> 与 <see cref="NetworkSessionAdapter"/>，
    /// 需要断开时只投关闭请求；重放期（<c>AwaitingResume</c>）丢弃命令不断开（T-3 §3）；
    /// 会话的业务拒绝不是断开条件，只记一行日志（T-2 §6、protocol §5）。
    /// </summary>
    private void PumpCommand(HostedConnection connection, in InboundFrame frame)
    {
        if (connection.AwaitingResume)
        {
            _log($"session-host: dropped command during resume replay seat={connection.Seat} conn={connection.Id}");
            return;
        }

        CommandSubmitter? submit = _adapter is null ? null : _adapter.Submit;
        bool handled = _commandIngress.Handle(
            connection.Seat,
            frame.Payload,
            _session?.Tick ?? 0,
            TryHandleLobbyCommand,
            submit,
            out string? closeReason,
            out SubmitResult result,
            deduplicate: _adapter is null);
        if (!handled)
        {
            _requests.Writer.TryWrite(HostRequest.Close(connection.Id, closeReason ?? "command-rejected"));
            return;
        }

        if (!result.Accepted)
        {
            _log($"session-host: command rejected seat={connection.Seat} request={result.RequestId} reason={result.Reason ?? "rejected"}");
        }
    }

    /// <summary>Ack 帧：<c>ack &lt; 0</c> 或 <c>ack &gt; LastSeq</c> 断开不夹取，范围内单调更新。</summary>
    private void PumpAck(HostedConnection connection, in InboundFrame frame)
    {
        if (!FrameCodec.TryParseAck(frame.Payload, out long ack))
        {
            _requests.Writer.TryWrite(HostRequest.Close(connection.Id, "malformed-ack"));
            return;
        }

        long lastSeq = _session is { } session ? StreamFor(session, connection)?.LastSeq ?? 0 : 0;
        AckDecision decision = AckRules.Evaluate(ack, lastSeq, connection.LastAckSeq, out long lastAckSeq);
        if (decision == AckDecision.Close)
        {
            _requests.Writer.TryWrite(HostRequest.Close(connection.Id, "ack-out-of-range"));
            return;
        }

        if (decision == AckDecision.Update)
        {
            connection.LastAckSeq = lastAckSeq;
        }
    }

    /// <summary>Ping 帧：回 Pong（protocol §3 的心跳方向是 C→S Ping / S→C Pong）。</summary>
    private void PumpPing(HostedConnection connection, in InboundFrame frame)
    {
        if (!FrameCodec.TryParsePing(frame.Payload))
        {
            _requests.Writer.TryWrite(HostRequest.Close(connection.Id, "malformed-ping"));
            return;
        }

        Span<byte> pong = stackalloc byte[FrameCodec.HeaderBytes];
        int length = SyncEncoder.WritePong(pong);
        TryEnqueueOutbound(connection, pong[..length]);
    }

    /// <summary>
    /// ③ 下发（T-2 §4/§6、C12）：取该连接所选流的新帧 <c>stream.Drain(lastSentSeq)</c>，经
    /// <see cref="BatchAssembler"/> 按 tick 与 seq 连续段组 Batch 后逐批入队；空 Drain 不发。
    /// 观战/未加入连接没有流；<c>LastSentSeq</c> 只在整批入队成功后推进。
    /// 状态类 Sync 由大厅广播（<c>Sync kind 4</c>）与 T-3 的重连权威快照负责，本方法不重复发状态帧。
    /// </summary>
    private void PumpOutbound(HostedConnection connection)
    {
        if (_session is not { } session || !connection.HandshakeComplete || connection.AwaitingResume)
        {
            return;
        }

        ISessionStream? stream = StreamFor(session, connection);
        if (stream is null)
        {
            return;
        }

        IReadOnlyList<StreamFrame> frames = stream.Drain(connection.LastSentSeq);
        if (frames.Count == 0)
        {
            return;
        }

        EnqueueBatches(connection, frames, long.MaxValue);
    }

    private bool EnqueueBatches(HostedConnection connection, IReadOnlyList<StreamFrame> frames, long maxSeqInclusive)
    {
        if (maxSeqInclusive < long.MaxValue && frames.Count > 0 && frames[^1].Seq > maxSeqInclusive)
        {
            List<StreamFrame> subset = new(frames.Count);
            foreach (StreamFrame frame in frames)
            {
                if (frame.Seq <= maxSeqInclusive)
                {
                    subset.Add(frame);
                }
            }

            frames = subset;
        }

        if (frames.Count == 0)
        {
            return true;
        }

        foreach (BatchPlan plan in BatchAssembler.Assemble(frames))
        {
            int length = FrameCodec.HeaderBytes + BatchEncoder.HeaderPayloadBytes + plan.Payload.Length;
            byte[] buffer = ArrayPool<byte>.Shared.Rent(length);
            try
            {
                int written = BatchEncoder.Write(buffer, new BatchHeader(plan.Tick, plan.SeqBase, plan.Count), plan.Payload);
                if (!TryEnqueueOutbound(connection, buffer.AsSpan(0, written)))
                {
                    return false;
                }
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(buffer);
            }

            connection.LastSentSeq = plan.SeqBase + plan.Count - 1;
        }

        return true;
    }

    private void EnqueueSingleFrameBatch(HostedConnection connection, StreamFrame frame) =>
        EnqueueBatches(connection, new[] { frame }, long.MaxValue);

    private void EnqueueSeatStateSync(HostedConnection connection, byte seat, SeatState state)
    {
        Span<byte> body = stackalloc byte[2];
        body[0] = seat;
        body[1] = (byte)state;
        Span<byte> frame = stackalloc byte[FrameCodec.HeaderBytes + SyncEncoder.KindBytes + 2];
        int length = SyncEncoder.Write(frame, SyncKinds.SeatState, body);
        TryEnqueueOutbound(connection, frame[..length]);
    }

    private void BroadcastSeatStateSync(byte seat, SeatState state, long excludeConnectionId = 0)
    {
        if (_connections.Count == 0)
        {
            return;
        }

        Span<byte> body = stackalloc byte[2];
        body[0] = seat;
        body[1] = (byte)state;
        Span<byte> frame = stackalloc byte[FrameCodec.HeaderBytes + SyncEncoder.KindBytes + 2];
        int length = SyncEncoder.Write(frame, SyncKinds.SeatState, body);

        foreach (HostedConnection connection in _connections.Values)
        {
            // T-4 §4/C6：Sync kind 2 为座位定向状态快照，不进观战队列（观战侧取流内 SeatStateChanged 0x19）。
            if (!connection.Closed
                && connection.HandshakeComplete
                && connection.Seat < SeatDirectory.SeatCount
                && !connection.AwaitingResume
                && connection.Id != excludeConnectionId)
            {
                TryEnqueueOutbound(connection, frame[..length]);
            }
        }
    }

    /// <summary>
    /// 连接 → 流的选流口径（T-2 §6、D-M2-41）：座位 0–3 取该座流；观战按槽位的全知标记取全景流或身份盲流；
    /// 未加入（无座位、无观战槽）返回 null。
    /// </summary>
    private ISessionStream? StreamFor(GameSession session, HostedConnection connection)
    {
        if (connection.Seat < SeatDirectory.SeatCount)
        {
            return session.GetStream(connection.Seat);
        }

        if (connection.Seat != UnboundSeat)
        {
            return null;
        }

        foreach (SpectatorSlot slot in _spectators.Snapshot())
        {
            if (slot.ConnectionId != connection.Id)
            {
                continue;
            }

            return slot.Omniscient ? session.GetStream(UnboundSeat) : session.Streams.ForSpectator();
        }

        return null;
    }

    /// <summary>
    /// ④ 心跳判死（T-2 §4、S7、protocol §3）：15s 无有效帧的连接投关闭请求；座位仍绑定在该连接上时先
    /// <c>SetSeatOffline</c>（宽限取开局配置的 <see cref="SessionConfig.GraceTicks"/>），座位状态经
    /// <c>SeatStateChanged</c> 进流、由 ③ 下发，流保留。5s Ping 是客户端方向（U6 用同一监视器）；
    /// 握手 5s 超时由 ⑤ <see cref="PumpLobby"/> 的 <see cref="EnforceHandshakeTimeout"/> 判定，这里不重复。
    /// </summary>
    private void PumpHeartbeat()
    {
        if (_connections.Count == 0)
        {
            return;
        }

        FillPumpScratch();
        foreach (HostedConnection connection in _pumpScratch)
        {
            if (connection.Closed || !connection.HandshakeComplete || !_heartbeat.IsDead(connection.LastFrameTimestamp))
            {
                continue;
            }

            // 先投关闭请求（①停 I/O），再由 CloseConnection 依次调 SetSeatOffline + Sync 1（T-3 §2 四步定序）。
            _log($"session-host: connection {connection.Id} heartbeat timeout");
            _requests.Writer.TryWrite(HostRequest.Close(connection.Id, "heartbeat-timeout"));
        }
    }

    /// <summary>判死前把仍绑定在该连接上的座位置宽限（只改状态并 emit，到期归会话 Step，T-2 §5/D-M2-47）。</summary>
    private void MarkSeatOffline(HostedConnection connection)
    {
        if (_session is not { IsStarted: true } session || connection.Seat >= SeatDirectory.SeatCount)
        {
            return;
        }

        if (!_seats.TryGet(connection.Seat, out SeatConnectionRef reference) || reference.ConnectionId != connection.Id)
        {
            return;
        }

        session.SetSeatOffline(connection.Seat, Math.Max(1, _sessionConfig?.GraceTicks ?? DefaultGraceTicks));
    }

    /// <summary>观战槽位目录：上限取选项 <see cref="TcpSessionHostOptions.SpectatorLimit"/>（T-4 §1）。</summary>
    public SpectatorDirectory Spectators => _spectators;

    /// <summary>四座绑定表；命令入站与 T-3 重连状态机共用（目录只记录，连接号仍由 Pump 分配）。</summary>
    internal SeatDirectory Seats => _seats;

    /// <summary>大厅状态机；命令入站（U5）与测试直接驱动。</summary>
    internal LobbyState Lobby => _lobby;

    /// <summary>命令适配器；大厅开局时创建，命令入站经它提交。</summary>
    internal NetworkSessionAdapter? Adapter => _adapter;

    /// <summary>当前活动会话；未开局为 null（供重连与托管测试核对）。</summary>
    internal GameSession? ActiveSession => _session;

    /// <summary>
    /// 大厅设置：<c>spectatorLimit</c>/<c>omniscientSpectator</c> 仅 Waiting 期可改（T-2 §3、D-M2-45）。
    /// 可在宿主线程之外调用：只写待应用标量，实际改目录与重发大厅态在下一拍 <see cref="PumpLobby"/> 完成。
    /// </summary>
    /// <param name="spectatorLimit">新观战上限 0–254；null 表示不改。Waiting 期可调到任意值，<c>0</c> 关闭观战且已有观战保留到断开或房间 Closed（T-4 §6）。</param>
    /// <param name="omniscientSpectator">是否全知观战；null 表示不改。</param>
    /// <returns>当前处于 Waiting 且参数合法返回 true；Playing/Closed 返回 false。</returns>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="spectatorLimit"/> 不在 0–254。</exception>
    public bool TryUpdateLobbySettings(int? spectatorLimit, bool? omniscientSpectator)
    {
        if (spectatorLimit is { } limit)
        {
            if (limit is < 0 or > SpectatorDirectory.MaxLimit)
            {
                throw new ArgumentOutOfRangeException(nameof(spectatorLimit), limit, $"观战上限必须在 0–{SpectatorDirectory.MaxLimit}。");
            }
        }

        if (Volatile.Read(ref _lobbyState) != LobbyStates.Waiting)
        {
            return false;
        }

        if (spectatorLimit is { } requestedLimit)
        {
            Volatile.Write(ref _pendingSpectatorLimit, requestedLimit);
        }

        if (omniscientSpectator is { } omniscient)
        {
            Volatile.Write(ref _pendingOmniscientSpectator, omniscient ? 1 : 0);
        }

        return true;
    }

    /// <summary>
    /// 大厅命令接线（U5 在 <c>PumpIngress</c> 最前面调用）：verb 6/7 由大厅消费、不再进命令入站。
    /// 观战或未绑定座位发来大厅命令时返回 true 并忽略（连接断开归命令入站）。
    /// </summary>
    /// <param name="verb">命令动词。</param>
    /// <param name="seat">连接绑定的座位；观战为 255。</param>
    /// <returns>是大厅命令（6/7）返回 true；其余返回 false。</returns>
    internal bool TryHandleLobbyCommand(byte verb, byte seat)
    {
        if (verb is not (LobbyVerbs.Start or LobbyVerbs.Ready))
        {
            return false;
        }

        if (seat >= SeatDirectory.SeatCount)
        {
            return true;
        }

        LobbyCommandResult result = _lobby.HandleCommand(verb, seat, CreateLobbySession, out GameSession? started);
        if (result == LobbyCommandResult.StartRequested && started is not null)
        {
            Session = started;
            started.Start();
            _adapter = new NetworkSessionAdapter(started, _seats, _spectators, () => NextConnectionId, _log);
            _log($"session-host: lobby started players={_lobby.PlayerCount}");
        }

        BroadcastLobbyState();
        return true;
    }

    /// <summary>⑤ 大厅收尾：应用待改设置、对账目录、<c>GameEnded</c> 后转 Closed 并断开全部连接（含观战）。</summary>
    private void PumpLobby()
    {
        bool settingsApplied = ApplyPendingLobbySettings();
        EnforceHandshakeTimeout();
        bool changed = ReconcileDirectories();

        if (_session is { IsGameOver: true } && _lobby.IsPlaying)
        {
            CaptureGameEndedState(_session);
            _adapter?.ClearAllBuckets();
            _lobby.Close();
            BroadcastLobbyState();
            CloseLobbyConnections();
            return;
        }

        if (settingsApplied || changed)
        {
            BroadcastLobbyState();
        }
    }

    /// <summary>应用 <see cref="TryUpdateLobbySettings"/> 暂存的设置；只在 Waiting 期生效。</summary>
    /// <returns>至少应用了一项返回 true，由调用方重发大厅态。</returns>
    private bool ApplyPendingLobbySettings()
    {
        bool applied = false;
        int limit = Volatile.Read(ref _pendingSpectatorLimit);
        if (limit >= 0)
        {
            Volatile.Write(ref _pendingSpectatorLimit, -1);
            if (_lobby.IsWaiting && _spectators.TrySetLimit(limit))
            {
                _spectatorLimit = limit;
                applied = true;
            }
            else
            {
                _log($"session-host: spectator limit {limit} not applied");
            }
        }

        int omniscient = Volatile.Read(ref _pendingOmniscientSpectator);
        if (omniscient >= 0)
        {
            Volatile.Write(ref _pendingOmniscientSpectator, -1);
            if (_lobby.IsWaiting)
            {
                _omniscientSpectator = omniscient;
                applied = true;
            }
        }

        return applied;
    }

    /// <summary>
    /// 握手 5s 超时（protocol §2）：未握手且超过 <see cref="TcpSessionHostOptions.HandshakeTimeoutSeconds"/>
    /// 的连接只投 <see cref="HostRequest.Close"/>，不占座、不发 Reject；判定用注入的 <see cref="_clock"/>。
    /// </summary>
    private void EnforceHandshakeTimeout()
    {
        int timeoutSeconds = _options.HandshakeTimeoutSeconds;
        if (timeoutSeconds < 1 || _connections.Count == 0)
        {
            return;
        }

        long now = _clock.GetTimestamp();
        long frequency = _clock.TimestampFrequency;
        foreach (HostedConnection connection in _connections.Values)
        {
            if (connection.Closed)
            {
                continue;
            }

            if (!connection.HandshakeComplete)
            {
                if (HandshakeTimeouts.HasExpired(connection.ConnectedTimestamp, now, frequency, timeoutSeconds))
                {
                    _requests.Writer.TryWrite(HostRequest.Close(connection.Id, "handshake-timeout"));
                }
            }
            else if (connection.AwaitingResume
                && HandshakeTimeouts.HasExpired(connection.LastFrameTimestamp, now, frequency, timeoutSeconds))
            {
                _requests.Writer.TryWrite(HostRequest.Close(connection.Id, "resume-timeout"));
            }
        }
    }

    /// <summary>
    /// 把已断开连接的座位绑定（仅 Waiting 期）与观战槽位清掉；Playing 期保留座位与 token 供断线重连（T-3 §1/§4）。
    /// </summary>
    private bool ReconcileDirectories()
    {
        bool changed = false;
        if (_lobby.IsWaiting)
        {
            for (byte seat = 0; seat < SeatDirectory.SeatCount; seat++)
            {
                if (!_seats.TryGet(seat, out SeatConnectionRef reference) || _connections.ContainsKey(reference.ConnectionId))
                {
                    continue;
                }

                _seats.Unbind(seat, reference.ConnectionId);
                if (_lobby.Leave(seat))
                {
                    changed = true;
                }
            }
        }

        foreach (SpectatorSlot slot in _spectators.Snapshot())
        {
            if (!_connections.ContainsKey(slot.ConnectionId))
            {
                _spectators.TryRemove(slot.ConnectionId, SpectatorLeaveReason.Disconnected, out _);
            }
        }

        return changed;
    }

    /// <summary>终局时保留各座 token 与 <c>GameEnded</c> 帧，供终局后重连只回 <c>GameEnded</c>（T-3 §6/C9）。</summary>
    private void CaptureGameEndedState(GameSession session)
    {
        for (byte seat = 0; seat < SeatDirectory.SeatCount; seat++)
        {
            if (_seats.TryGet(seat, out SeatConnectionRef reference))
            {
                _closedSeatTokens[seat] = reference.PlayerToken.ToArray();
            }
        }

        IReadOnlyList<StreamFrame> frames = session.Streams.ForPanorama().GetFramesFrom(1);
        for (int index = frames.Count - 1; index >= 0; index--)
        {
            if (frames[index].Kind == StreamEventKind.GameEnded)
            {
                _gameEndedFrame = frames[index];
                break;
            }
        }
    }

    /// <summary>向全部已握手连接（四座 + 观战）重发 <c>Sync kind 4</c> 五字节大厅态。</summary>
    private void BroadcastLobbyState()
    {
        LobbyStatePayload payload = _lobby.Snapshot;
        Volatile.Write(ref _lobbyState, payload.State);
        if (_connections.Count == 0)
        {
            return;
        }

        Span<byte> frame = stackalloc byte[FrameCodec.HeaderBytes + SyncEncoder.KindBytes + LobbyStatePayload.PayloadBytes];
        Span<byte> body = stackalloc byte[LobbyStatePayload.PayloadBytes];
        payload.WriteTo(body);
        int length = SyncEncoder.Write(frame, SyncKinds.Lobby, body);

        foreach (HostedConnection connection in _connections.Values)
        {
            if (!connection.Closed && connection.HandshakeComplete)
            {
                TryEnqueueOutbound(connection, frame[..length]);
            }
        }
    }

    /// <summary>握手设置快照：内容哈希、房间码、密码、tick 率与 settings 六键取值。</summary>
    private HandshakeSettings CurrentHandshakeSettings() =>
        new(
            _options.Content.ContentHash,
            _options.RoomCode,
            _options.Password,
            (byte)Math.Clamp(TickRate, 1, byte.MaxValue),
            _options.Template?.TurnTimeoutTicks ?? DefaultTurnTimeoutTicks,
            _options.Template?.ResponseTimeoutTicks ?? DefaultResponseTimeoutTicks,
            _spectatorLimit,
            Volatile.Read(ref _omniscientSpectator) != 0);

    /// <summary>大厅开局：按已加入座位派生 <see cref="SessionConfig"/> 并交给会话工厂；失败返回 null。</summary>
    private GameSession? CreateLobbySession(LobbyStartPlan plan)
    {
        try
        {
            SessionConfig config = plan.ToSessionConfig(_options.Template);
            GameSession session = Sessions.Create(config, _options.Content, _options.Tables, NextSessionSeed(), recorder: null, replayId: "");
            _sessionConfig = config;
            return session;
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException)
        {
            _log($"session-host: lobby start failed: {ex.Message}");
            return null;
        }
    }

    /// <summary>会话随机种子：服务端唯一随机源，只在这里取一次。</summary>
    private static ulong NextSessionSeed() =>
        BinaryPrimitives.ReadUInt64LittleEndian(RandomNumberGenerator.GetBytes(sizeof(ulong)));

    /// <summary><c>GameEnded</c> 后关房：清空两目录并断开全部连接（含观战，D-M2-44）。</summary>
    private void CloseLobbyConnections()
    {
        for (byte seat = 0; seat < SeatDirectory.SeatCount; seat++)
        {
            if (_seats.TryGet(seat, out SeatConnectionRef reference))
            {
                _seats.Unbind(seat, reference.ConnectionId);
            }
        }

        ReleaseSpectators(SpectatorLeaveReason.RoomClosed);

        long[] connectionIds = [.. _connections.Keys];
        foreach (long connectionId in connectionIds)
        {
            CloseConnection(connectionId, "game-ended");
        }
    }

    /// <summary>登记一条新接受的连接：宿主线程取号、入表，然后放行读/写任务；宿主已在收尾时直接关闭。</summary>
    private void AcceptConnection(IConnection connection)
    {
        if (Volatile.Read(ref _stopping))
        {
            DiscardUnregisteredConnection(connection, "host-stopped");
            return;
        }

        long connectionId = AllocateConnectionId();
        CancellationTokenSource lifetime = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token);
        CancellationTokenSource readLifetime = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token);
        long now = _clock.GetTimestamp();
        HostedConnection hosted = new(connectionId, connection, lifetime, readLifetime)
        {
            ConnectedTimestamp = now,
            LastFrameTimestamp = now,
        };
        _connections.Add(connectionId, hosted);
        _heartbeat.Register(connectionId);

        // 先登记再放行 I/O 任务：连接表与连接号只有宿主线程写（D-M2-36/D-M2-43）。
        hosted.ReadTask = Task.Run(() => ReadLoopAsync(hosted));
        hosted.WriteTask = Task.Run(() => WriteLoopAsync(hosted));
    }

    /// <summary>
    /// 单连接关闭唯一归口（D-M2-36、CR-M2T2-25/O2）：注销连接表 → 关读侧（入站队列 + 读令牌）→
    /// 出站队列 <c>TryComplete</c> → 等写任务 ≤1s 把已排队的帧发完 → 取消写令牌并回收残留出站缓冲 →
    /// join 读任务（≤1s）→ 关 socket → 再 join 读任务（关 socket 解阻塞）→ 释放两个连接令牌。
    /// 顺序让 <c>GameEnded→Closed</c> 的末条 <c>Sync kind 4</c> 有机会发出；取消落在排空之后，
    /// 而读侧先停保证不再有新帧入站。读/写任务与派发逻辑只投 <see cref="HostRequest.Close"/>；
    /// 本方法不递归，积压的关闭请求由 Pump 排空。
    /// </summary>
    private void CloseConnection(long connectionId, string reason)
    {
        if (!_connections.Remove(connectionId, out HostedConnection? connection))
        {
            return;
        }

        connection.Closed = true;

        // ① 关读侧：入站队列收口，读令牌取消让挂起的帧读退出；写任务仍在跑，出站帧不受影响。
        connection.Inbound.Writer.TryComplete();
        connection.ReadLifetime.Cancel();

        // ② 排空出站：TryComplete 后写任务读完剩余帧即退出（不取消写令牌，否则队列里的末条 Sync 会被丢）。
        connection.Outbound.Writer.TryComplete();
        JoinTask(connection.WriteTask, WriteDrainMilliseconds);

        // ③ 清理残留：1s 内仍没发完的帧归还缓冲，再取消写令牌；Closed 已置位，不会再有新帧入队。
        connection.Lifetime.Cancel();
        while (connection.Outbound.Reader.TryRead(out OutboundFrame pending))
        {
            pending.Release();
        }

        // ④ 读任务可能卡在 socket 读上不响应取消：先有界 join，未退出再由 Close 解阻塞并补一次有界 join。
        JoinTask(connection.ReadTask, ReadJoinMilliseconds);
        connection.Connection.Close(reason);
        if (!JoinTask(connection.ReadTask, ReadJoinMilliseconds))
        {
            _log($"session-host: connection {connectionId} read task still running after close");
        }

        // 读/写任务已结束，连接令牌不在任务使用期间释放。
        connection.Lifetime.Dispose();
        connection.ReadLifetime.Dispose();
        _heartbeat.Forget(connectionId);
        _log($"session-host: connection {connectionId} closed reason={reason}");

        // T-3 §2 四步定序：先停 I/O（①关连接），再改座位状态（②SetSeatOffline + ③Sync 1，④保留流）。
        HandleSeatDisconnectAfterClose(connection, reason);
    }

    private void HandleSeatDisconnectAfterClose(HostedConnection connection, string reason)
    {
        if (connection.Seat >= SeatDirectory.SeatCount
            || _session is not { IsStarted: true, IsGameOver: false } session)
        {
            return;
        }

        if (reason is "replaced-by-reconnect" or "game-ended" or "host-stopped")
        {
            return;
        }

        if (!_seats.TryGet(connection.Seat, out SeatConnectionRef reference) || reference.ConnectionId != connection.Id)
        {
            return;
        }

        if (connection.AwaitingResume)
        {
            // 重连在 ResumeSeat 前中断：清 ReconnectPending，还原原 Grace 与原剩余 deadline（T-3 §1 转移表第 6 行）。
            session.CancelReconnect(connection.Seat);
            return;
        }

        SeatState before = session.GetSeatState(connection.Seat);
        MarkSeatOffline(connection);
        if (before == SeatState.Online && session.GetSeatState(connection.Seat) == SeatState.Grace)
        {
            _log($"LAN GRACE seat={connection.Seat}");
            BroadcastSeatStateSync(connection.Seat, SeatState.Grace);
        }
    }

    /// <summary>逐槽释放观战（Stop 用 <see cref="SpectatorLeaveReason.HostStopped"/>，关房用 <see cref="SpectatorLeaveReason.RoomClosed"/>）。</summary>
    /// <param name="reason">释放原因；目录不保存，只作调用方口径。</param>
    private void ReleaseSpectators(SpectatorLeaveReason reason)
    {
        foreach (SpectatorSlot slot in _spectators.Snapshot())
        {
            _spectators.TryRemove(slot.ConnectionId, reason, out _);
        }
    }

    /// <summary>有界等待任务结束；超时与任务失败都不抛出，关闭流程只关心「是否已退出」。</summary>
    private static bool JoinTask(Task task, int milliseconds)
    {
        try
        {
            return task.Wait(milliseconds);
        }
        catch (AggregateException)
        {
            // 任务的失败已由它自己投 Close 请求（或由关闭原因记录），这里只做限时等待。
            return false;
        }
    }

    /// <summary>关闭全部连接：先排空未登记的新连接与积压请求，再按连接表逐条关闭。</summary>
    private void ShutdownConnections(string reason)
    {
        DrainPendingRequests(reason);

        if (_connections.Count == 0)
        {
            return;
        }

        long[] connectionIds = [.. _connections.Keys];
        foreach (long connectionId in connectionIds)
        {
            CloseConnection(connectionId, reason);
        }
    }

    /// <summary>排空请求队列：未登记的接受请求在此关闭，关闭请求由连接表关闭覆盖。</summary>
    private void DrainPendingRequests(string reason)
    {
        while (_requests.Reader.TryRead(out HostRequest request))
        {
            if (request.Connection is IConnection unregistered)
            {
                DiscardUnregisteredConnection(unregistered, reason);
            }
        }
    }

    /// <summary>
    /// 关闭尚未登记的传入连接：关闭归口的接受侧分支。此时连接不在连接表、没有读/写任务，
    /// 不需要 <see cref="CloseConnection"/> 的注销与 join 步骤，直接 <see cref="IConnection.Close"/>；
    /// 已登记连接仍只经 <see cref="CloseConnection"/> 关闭（D-M2-36）。
    /// </summary>
    private static void DiscardUnregisteredConnection(IConnection connection, string reason) =>
        connection.Close(reason);

    /// <summary>
    /// 投一帧给写任务：出站队列 64 满即投关闭请求（T-2 §4、D-M2-52），返回是否已入队。
    /// 帧字节从 <see cref="ArrayPool{T}"/> 租借，由写任务发送后归还，调用方交出所有权。
    /// </summary>
    private bool TryEnqueueOutbound(HostedConnection connection, ReadOnlySpan<byte> frame)
    {
        if (connection.Closed || frame.IsEmpty)
        {
            return false;
        }

        byte[] buffer = ArrayPool<byte>.Shared.Rent(frame.Length);
        frame.CopyTo(buffer);
        if (connection.Outbound.Writer.TryWrite(new OutboundFrame(buffer, frame.Length)))
        {
            return true;
        }

        ArrayPool<byte>.Shared.Return(buffer);
        _requests.Writer.TryWrite(HostRequest.Close(connection.Id, "outbound-full"));
        return false;
    }

    /// <summary>宿主线程主体：按 <c>1/TickRate</c> 间隔调 <see cref="Pump"/>，停止标志置位后收尾。</summary>
    private void PumpLoop()
    {
        long interval = Math.Max(1, _clock.TimestampFrequency / TickRate);
        long nextTick = _clock.GetTimestamp();
        try
        {
            while (!Volatile.Read(ref _stopping))
            {
                Pump();
                nextTick += interval;
                long now = _clock.GetTimestamp();
                long remaining = nextTick - now;
                if (remaining <= 0)
                {
                    nextTick = now;
                    continue;
                }

                int waitMilliseconds = (int)Math.Clamp(
                    Math.Ceiling(remaining * 1000.0 / _clock.TimestampFrequency),
                    1,
                    StopJoinMilliseconds);
                _tickGate.Wait(waitMilliseconds);
            }
        }
        catch (Exception ex)
        {
            // 宿主线程已死：置停止标志并停接受，避免「无人 Pump 却仍在收连接」的半死状态。
            Volatile.Write(ref _stopping, true);
            Volatile.Write(ref _stopRequested, 1);
            _log($"session-host: pump stopped on {ex.GetType().Name}: {ex.Message}; host marked stopped");
            StopAccepting();
        }
        finally
        {
            // 宿主线程退出前的收尾：连接与观战槽都在本线程释放（Stop 未能在 5s 内 join 时也由这里兜底）。
            ShutdownConnections("host-stopped");
            ReleaseSpectators(SpectatorLeaveReason.HostStopped);
        }
    }

    /// <summary>接受循环：接受一条就投 <see cref="HostRequest.AcceptRequest"/>，取号与登记留给宿主线程。</summary>
    private async Task AcceptLoopAsync(CancellationToken token)
    {
        while (!token.IsCancellationRequested)
        {
            IConnection connection;
            try
            {
                connection = await _transport.AcceptAsync(token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                return;
            }
            catch (ObjectDisposedException)
            {
                return;
            }
            catch (Exception ex)
            {
                // 停接受时关监听 socket 会让挂起的 Accept 以套接字异常结束，属正常收尾，不刷日志。
                if (!token.IsCancellationRequested)
                {
                    _log($"session-host: accept stopped on {ex.GetType().Name}: {ex.Message}");
                }

                return;
            }

            if (Volatile.Read(ref _stopping) || token.IsCancellationRequested)
            {
                DiscardUnregisteredConnection(connection, "host-stopped");
                return;
            }

            if (!_requests.Writer.TryWrite(HostRequest.AcceptRequest(connection)))
            {
                DiscardUnregisteredConnection(connection, "host-stopped");
            }
        }
    }

    /// <summary>
    /// 每连接读任务：按 <c>4 + length</c> 切帧、解码帧壳，把 payload 投入有界入站队列。
    /// EOF/坏帧/异常只投关闭请求，不自行关闭连接。
    /// </summary>
    private async Task ReadLoopAsync(HostedConnection connection)
    {
        // 读侧用独立令牌：关闭归口先停读、再排空出站，写任务不随读任务一起被取消（CR-M2T2-25/O2）。
        CancellationToken token = connection.ReadLifetime.Token;
        byte[] buffer = ArrayPool<byte>.Shared.Rent(FrameCodec.MaxFrameBytes + FrameCodec.LengthPrefixBytes);
        try
        {
            while (!token.IsCancellationRequested)
            {
                FrameReadStatus status = await connection.Connection.ReadFrameAsync(buffer, token).ConfigureAwait(false);
                if (status == FrameReadStatus.Closed)
                {
                    _requests.Writer.TryWrite(HostRequest.Close(connection.Id, "peer-closed"));
                    return;
                }

                if (status == FrameReadStatus.Malformed)
                {
                    _requests.Writer.TryWrite(HostRequest.Close(connection.Id, "malformed-frame"));
                    return;
                }

                int declaredLength = (int)BinaryPrimitives.ReadUInt32LittleEndian(buffer);
                int frameLength = FrameCodec.LengthPrefixBytes + declaredLength;
                if (!FrameCodec.TryReadFrame(buffer.AsSpan(0, frameLength), out byte type, out ReadOnlySpan<byte> payload))
                {
                    _requests.Writer.TryWrite(HostRequest.Close(connection.Id, "malformed-frame"));
                    return;
                }

                InboundFrame frame = new(connection.Id, type, payload.ToArray());
                if (!connection.Inbound.Writer.TryWrite(frame))
                {
                    // 有界 256：满时等待，背压传回读循环，不丢帧。
                    await connection.Inbound.Writer.WriteAsync(frame, token).ConfigureAwait(false);
                }
            }
        }
        catch (OperationCanceledException)
        {
            // 关闭时取消，正常退出。
        }
        catch (ChannelClosedException)
        {
            // 队列已被关闭归口关闭。
        }
        catch (ObjectDisposedException)
        {
            // 套接字已关闭。
        }
        catch (Exception ex)
        {
            _requests.Writer.TryWrite(HostRequest.Close(connection.Id, $"read-failed:{ex.GetType().Name}"));
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    /// <summary>每连接写任务：只调 <paramref name="connection"/> 的 <c>SendAsync</c>，发送后归还租借缓冲。</summary>
    private async Task WriteLoopAsync(HostedConnection connection)
    {
        CancellationToken token = connection.Lifetime.Token;
        try
        {
            while (!token.IsCancellationRequested)
            {
                OutboundFrame frame = await connection.Outbound.Reader.ReadAsync(token).ConfigureAwait(false);
                try
                {
                    await connection.Connection.SendAsync(frame.Memory, token).ConfigureAwait(false);
                }
                finally
                {
                    frame.Release();
                }
            }
        }
        catch (OperationCanceledException)
        {
            // 关闭时取消，正常退出。
        }
        catch (ChannelClosedException)
        {
            // 队列已被关闭归口关闭。
        }
        catch (Exception ex)
        {
            _requests.Writer.TryWrite(HostRequest.Close(connection.Id, $"write-failed:{ex.GetType().Name}"));
        }
    }

    /// <summary>宿主线程的请求（接受/关闭）：I/O 任务与非宿主线程只经它改变连接表。</summary>
    private readonly struct HostRequest
    {
        private HostRequest(HostRequestKind kind, long connectionId, IConnection? connection, string? reason)
        {
            Kind = kind;
            ConnectionId = connectionId;
            Connection = connection;
            Reason = reason;
        }

        internal HostRequestKind Kind { get; }

        internal long ConnectionId { get; }

        internal IConnection? Connection { get; }

        internal string? Reason { get; }

        /// <summary>接受请求（C7 的 <c>AcceptRequest</c>）：携带尚未登记的连接，由 Pump 取号入表。</summary>
        internal static HostRequest AcceptRequest(IConnection connection) =>
            new(HostRequestKind.AcceptRequest, 0, connection, null);

        internal static HostRequest Close(long connectionId, string reason) =>
            new(HostRequestKind.Close, connectionId, null, reason);
    }

    /// <summary>请求种类；<see cref="AcceptRequest"/> 带连接，<see cref="Close"/> 带连接号与原因。</summary>
    private enum HostRequestKind : byte
    {
        AcceptRequest = 0,
        Close = 1,
    }

    /// <summary>读任务交给宿主线程的一帧：连接号、帧类型与已复制的 payload。</summary>
    private readonly struct InboundFrame
    {
        internal InboundFrame(long connectionId, byte type, byte[] payload)
        {
            ConnectionId = connectionId;
            Type = type;
            Payload = payload;
        }

        internal long ConnectionId { get; }

        internal byte Type { get; }

        internal byte[] Payload { get; }
    }

    /// <summary>写任务待发的整帧：字节从池租借，发送完成由写任务 <see cref="Release"/> 归还。</summary>
    private readonly struct OutboundFrame
    {
        internal OutboundFrame(byte[] buffer, int length)
        {
            Buffer = buffer;
            Length = length;
        }

        internal byte[] Buffer { get; }

        internal int Length { get; }

        internal ReadOnlyMemory<byte> Memory => Buffer.AsMemory(0, Length);

        internal void Release()
        {
            if (Buffer.Length > 0)
            {
                ArrayPool<byte>.Shared.Return(Buffer);
            }
        }
    }

    /// <summary>
    /// 一条被宿主接管的连接：I/O 任务、两个有界队列与只由宿主线程写的连接态。
    /// 字段语义供 U4/U5 接线：<see cref="Seat"/>、<see cref="HandshakeComplete"/>、<see cref="LastAckSeq"/>、
    /// <see cref="LastSentSeq"/>、<see cref="ConnectedTimestamp"/>、<see cref="LastFrameTimestamp"/>。
    /// </summary>
    private sealed class HostedConnection
    {
        internal HostedConnection(
            long id,
            IConnection connection,
            CancellationTokenSource lifetime,
            CancellationTokenSource readLifetime)
        {
            Id = id;
            Connection = connection;
            Lifetime = lifetime;
            ReadLifetime = readLifetime;
            Inbound = Channel.CreateBounded<InboundFrame>(new BoundedChannelOptions(InboundCapacity)
            {
                FullMode = BoundedChannelFullMode.Wait,
                SingleReader = true,
                SingleWriter = true,
            });
            Outbound = Channel.CreateBounded<OutboundFrame>(new BoundedChannelOptions(OutboundCapacity)
            {
                FullMode = BoundedChannelFullMode.Wait,
                SingleReader = true,
                SingleWriter = true,
            });
        }

        internal long Id { get; }

        internal IConnection Connection { get; }

        /// <summary>写任务与发送的取消源；关闭归口在出站排空之后才取消它。</summary>
        internal CancellationTokenSource Lifetime { get; }

        /// <summary>读任务专用取消源；关闭归口最先取消它，让读侧先停（O2）。</summary>
        internal CancellationTokenSource ReadLifetime { get; }

        internal Channel<InboundFrame> Inbound { get; }

        internal Channel<OutboundFrame> Outbound { get; }

        internal Task ReadTask { get; set; } = Task.CompletedTask;

        internal Task WriteTask { get; set; } = Task.CompletedTask;

        /// <summary>关闭归口置位后不再派发、不再下发。</summary>
        internal bool Closed { get; set; }

        /// <summary>握手是否已完成；由 U4 在 Welcome/Reject 后置位，置位前帧走 <c>PumpHandshake</c>。</summary>
        internal bool HandshakeComplete { get; set; }

        /// <summary>绑定座位；未绑定（观战/未加入）为 <see cref="UnboundSeat"/>。</summary>
        internal byte Seat { get; set; } = UnboundSeat;

        /// <summary>接受时刻的时间戳，握手 5s 超时由 U5 用它加 <c>HandshakeTimeoutSeconds</c> 算。</summary>
        internal long ConnectedTimestamp { get; set; }

        /// <summary>最近一个有效帧的时间戳；15s 无帧判死由 U5 用它。</summary>
        internal long LastFrameTimestamp { get; set; }

        /// <summary>客户端最后应用的 seq（Ack 单调不减，U5 写）。</summary>
        internal long LastAckSeq { get; set; }

        /// <summary>已下发到的 seq（Batch 组帧起点，U5 写）。</summary>
        internal long LastSentSeq { get; set; }

        /// <summary>重连 Hello 已发 Welcome、等待 Resume 完成重放期间置位：门控实时帧并丢弃入站命令（T-3 §4）。</summary>
        internal bool AwaitingResume { get; set; }
    }
}
