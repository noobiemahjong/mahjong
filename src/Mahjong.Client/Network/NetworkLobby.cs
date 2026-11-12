using System.Buffers.Binary;
using System.Net;
using System.Net.Sockets;
using RandomNumberGenerator = System.Security.Cryptography.RandomNumberGenerator;
using Godot;
using Mahjong.Core.Protocol;
using Mahjong.Session.Network;
using Mahjong.Session.Network.Discovery;

namespace Mahjong.Client.Network;

/// <summary>
/// 加入/观战模式的启动参数（T-2 §7）：目标 IPv4、游戏端口与角色。参数值在构造时校验。
/// </summary>
public sealed class LanJoinOptions
{
    /// <summary>缺省玩家名；协议 v1 没有改名界面。</summary>
    public const string DefaultPlayerName = "玩家";

    /// <summary>创建直连参数。</summary>
    /// <param name="address">房主 IPv4 地址。</param>
    /// <param name="gamePort">房主 TCP 游戏端口，1–65535。</param>
    /// <param name="role">0 玩家 / 1 观战。</param>
    /// <exception cref="ArgumentNullException"><paramref name="address"/> 为 null。</exception>
    /// <exception cref="ArgumentOutOfRangeException">端口越界或角色不是 0/1。</exception>
    public LanJoinOptions(IPAddress address, int gamePort, byte role)
    {
        ArgumentNullException.ThrowIfNull(address);
        ArgumentOutOfRangeException.ThrowIfLessThan(gamePort, 1);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(gamePort, 65535);
        if (role != HandshakeRoles.Player && role != HandshakeRoles.Spectator)
        {
            throw new ArgumentOutOfRangeException(nameof(role), role, "角色必须是 0（玩家）或 1（观战）。");
        }

        Address = address;
        GamePort = gamePort;
        Role = role;
    }

    /// <summary>房主地址。</summary>
    public IPAddress Address { get; }

    /// <summary>房主 TCP 游戏端口。</summary>
    public int GamePort { get; }

    /// <summary>0 玩家 / 1 观战。</summary>
    public byte Role { get; }

    /// <summary>是否观战角色；观战的 <c>Welcome.selfSeat</c> 恒 255。</summary>
    public bool IsSpectator => Role == HandshakeRoles.Spectator;

    /// <summary>直连端点；单端点候选由此合成。</summary>
    public IPEndPoint EndPoint => new(Address, GamePort);
}

/// <summary>
/// 客户端大厅（T-2 §7、D-M2-21）：经 <see cref="RoomJoinClient"/> 加入（三态），
/// <c>Welcome</c> 后打印一次 `LAN JOINED seat=&lt;n&gt;`，然后在后台读帧（Batch/Sync/Ping），
/// 并把 <see cref="SendReady"/>/<see cref="SendStart"/> 直写成 verb 7/6 的 Command 帧——
/// 不经 <c>InputRouter</c>、不进 <c>GameSession.Submit</c>（服务端由大厅消费）。
/// 事件在网络线程触发；订阅方（UI）自己 <c>Callable.From(...).CallDeferred()</c> 回主线程。
/// </summary>
public sealed class NetworkLobby : IAsyncDisposable
{
    /// <summary>加入成功标记前缀；座位取 <c>Welcome.selfSeat</c>（观战 255，T-5 §1）。</summary>
    public const string JoinedMarkerPrefix = "LAN JOINED seat=";

    /// <summary>Command payload 字节数：<c>i64 requestId, i64 clientSeq, u8 verb, u16 slot, u16 cardId</c>。</summary>
    private const int CommandPayloadBytes = 21;

    /// <summary>Batch 头字节数：<c>tick i64, seqBase i64, count u16</c>。</summary>
    private const int BatchHeaderBytes = 18;

    /// <summary>心跳轮询节拍：直接取 <see cref="HeartbeatMonitor.PingIntervalMilliseconds"/>，不另设第二套计时语义。</summary>
    private static readonly TimeSpan HeartbeatInterval =
        TimeSpan.FromMilliseconds(HeartbeatMonitor.PingIntervalMilliseconds);

    /// <summary>本实例只持有一条连接，心跳登记号固定为 1（只在本监视器内去重，与宿主连接号无关）。</summary>
    private const long HeartbeatConnectionId = 1;

    /// <summary>加入被本端取消时回给调用方的失败原因，不上界面。</summary>
    private const string CancelledReason = "cancelled";

    /// <summary>缺省 tick 率，与房主模板一致；直连候选没有发现应答可读。</summary>
    private const byte DefaultTickRate = 10;

    /// <summary>直连候选的房间名与房主名：没有发现应答，只用于列表文案。</summary>
    private const string DirectRoomName = "直连房间";

    private readonly TimeProvider _clock = TimeProvider.System;
    private readonly RoomJoinClient _joiner;
    private readonly CancellationTokenSource _cts = new();
    private readonly CancellationToken _token;
    private readonly HeartbeatMonitor _heartbeat;
    private readonly SemaphoreSlim _sendGate = new(1, 1);
    private readonly object _lifecycleGate = new();
    private int _disposed;

    private IConnection? _connection;
    private Task? _readTask;
    private Task? _heartbeatTask;
    private RoomList? _roomList;
    private long _clientSeq;
    private long _lastAckSeq;
    private long _lastInboundTimestamp;

    /// <summary>创建大厅客户端；加入前不建立任何连接。</summary>
    /// <param name="role">0 玩家 / 1 观战；决定 Hello 的 role 与 <c>LAN JOINED</c> 的座位值。</param>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="role"/> 不是 0/1。</exception>
    public NetworkLobby(byte role = HandshakeRoles.Player)
    {
        if (role != HandshakeRoles.Player && role != HandshakeRoles.Spectator)
        {
            throw new ArgumentOutOfRangeException(nameof(role), role, "角色必须是 0（玩家）或 1（观战）。");
        }

        Role = role;
        _token = _cts.Token;
        _heartbeat = new HeartbeatMonitor(_clock);
        _joiner = new RoomJoinClient(new TcpTransport(), _clock);
    }

    /// <summary>收到 Welcome：加入成功，参数是服务端回写的座位与 token。</summary>
    public event Action<WelcomeMessage>? Joined;

    /// <summary>被服务端 Reject：参数是 0–7 的 reason。</summary>
    public event Action<byte>? Rejected;

    /// <summary>连接/握手失败：参数是人类可读原因，不上线。</summary>
    public event Action<string>? Failed;

    /// <summary>收到 <c>Sync kind 4</c> 大厅态（五字段，U4 §5.4）。</summary>
    public event Action<LobbyStatePayload>? LobbyChanged;

    /// <summary>读循环结束（对端关闭、坏帧或本端释放）。</summary>
    public event Action? Closed;

    /// <summary>本连接的角色：0 玩家 / 1 观战。</summary>
    public byte Role { get; }

    /// <summary>最近一次 <c>Sync kind 4</c> 大厅态；未收到时为 null。</summary>
    public LobbyStatePayload? Lobby { get; private set; }

    /// <summary>加入成功后的活动连接；未加入时为 null。所有权归本实例。</summary>
    public IConnection? Connection => _connection;

    /// <summary>
    /// 直连加入（<c>--join</c>/<c>--spectate</c>）：用单端点候选走 <see cref="RoomJoinClient"/>，
    /// 因此端点预算 2s、总预算 5s、房间码为空（单房）。
    /// </summary>
    /// <param name="options">目标地址、端口与角色；角色与本实例的角色一致。</param>
    /// <param name="password">房间密码；无密码为空串。</param>
    /// <param name="cancellationToken">外部取消令牌。</param>
    /// <returns>加入三态结果。</returns>
    /// <exception cref="ArgumentNullException"><paramref name="options"/> 或 <paramref name="password"/> 为 null。</exception>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="options"/> 的角色与本实例不同。</exception>
    public Task<RoomJoinResult> JoinAsync(
        LanJoinOptions options,
        string password,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(password);
        if (options.Role != Role)
        {
            throw new ArgumentOutOfRangeException(nameof(options), options.Role, "角色必须与本实例一致。");
        }

        return JoinCandidateAsync(CreateDirectCandidate(options), password, cancellationToken);
    }

    /// <summary>
    /// 按候选加入（发现或手输的 <see cref="RoomCandidate"/>）：三态结果照原样返回，
    /// 成功时启动读循环并打印一次 <c>LAN JOINED</c>。
    /// </summary>
    /// <param name="candidate">房间候选；<c>RoomCode</c> 回填 Hello。</param>
    /// <param name="password">房间密码；无密码为空串。</param>
    /// <param name="cancellationToken">外部取消令牌。</param>
    /// <returns>加入三态结果。</returns>
    /// <exception cref="ArgumentNullException"><paramref name="candidate"/> 或 <paramref name="password"/> 为 null。</exception>
    public async Task<RoomJoinResult> JoinCandidateAsync(
        RoomCandidate candidate,
        string password,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(candidate);
        ArgumentNullException.ThrowIfNull(password);
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);

        // 在途加入随本实例释放一起取消：场景退出后不再打印 LAN JOINED、也不再起读循环（U6-5）。
        using CancellationTokenSource linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _token);
        RoomJoinResult result = await _joiner
            .JoinAsync(candidate, new RoomJoinRequest(LanJoinOptions.DefaultPlayerName, password, 0, Role), linked.Token)
            .ConfigureAwait(false);

        // 加入与释放竞争时以本端取消为准：交还连接所有权，不进入已释放的读循环。
        if (_token.IsCancellationRequested)
        {
            if (result.Connection is { } cancelledConnection)
            {
                await cancelledConnection.DisposeAsync().ConfigureAwait(false);
            }

            return RoomJoinResult.Failed(CancelledReason, 0);
        }

        IConnection? abandoned = null;
        switch (result.Status)
        {
            case RoomJoinStatus.Joined when result.Welcome is { } welcome && result.Connection is { } connection:
                // 发布连接、打标记与起两个循环都在生命周期锁内完成；释放流程持同一把锁取连接，
                // 因此取消后不会再把连接挂到已释放实例上（U6-r2-2）。
                lock (_lifecycleGate)
                {
                    if (Volatile.Read(ref _disposed) != 0)
                    {
                        abandoned = connection;
                    }
                    else
                    {
                        _connection = connection;
                        Volatile.Write(ref _lastInboundTimestamp, _clock.GetTimestamp());
                        _heartbeat.Register(HeartbeatConnectionId);
                        GD.Print(JoinedMarkerPrefix + welcome.SelfSeat.ToString());
                        _readTask = Task.Run(() => ReadLoopAsync(connection, _token), _token);
                        _heartbeatTask = Task.Run(() => HeartbeatLoopAsync(connection, _token), _token);
                    }
                }

                if (abandoned is not null)
                {
                    await abandoned.DisposeAsync().ConfigureAwait(false);
                    return RoomJoinResult.Failed(CancelledReason, 0);
                }

                Joined?.Invoke(welcome);
                break;

            case RoomJoinStatus.Rejected:
                Rejected?.Invoke(result.RejectReason);
                break;

            default:
                Failed?.Invoke(result.FailureReason ?? "connect-failed");
                break;
        }

        return result;
    }

    /// <summary>
    /// 接 T-1 的 <see cref="RoomList"/> 接缝：订阅 <c>JoinRequested</c>，加入结果回写
    /// <c>RoomList.OnConnectResult</c>（经 <c>CallDeferred</c> 回主线程）。重复调用会先解绑旧列表。
    /// </summary>
    /// 产品内暂无调用方：普通启动直接进 <c>res://LocalGame.tscn</c>，不建大厅实例；组装点归 T-5 §3 步 1
    /// （房间列表 → 加入 → 大厅），由承载场景在 <c>_Ready</c> 里对本实例调用本方法。
    /// <param name="roomList">房间列表控制；传 null 只解绑。</param>
    public void AttachRoomList(RoomList? roomList)
    {
        RoomList? previous = Interlocked.Exchange(ref _roomList, roomList);
        if (ReferenceEquals(previous, roomList))
        {
            return;
        }

        if (previous is not null)
        {
            previous.JoinRequested -= OnJoinRequested;
        }

        if (roomList is not null)
        {
            roomList.JoinRequested += OnJoinRequested;
        }
    }

    /// <summary>发送大厅 Ready（verb 7）：观战不发按钮命令；直写 Command 帧，不经 <c>InputRouter</c>，重复发送幂等。</summary>
    public void SendReady()
    {
        // 观战的 selfSeat 恒 255，宿主侧一律按 seat-not-bound 断开；角色早退让任何调用方都发不出这条命令。
        if (Role != HandshakeRoles.Player)
        {
            return;
        }

        SendLobbyCommand(LobbyVerbs.Ready);
    }

    /// <summary>发送大厅 Start（verb 6）：观战不发按钮命令；仅房主座有效，非房主发送被服务端忽略。</summary>
    public void SendStart()
    {
        if (Role != HandshakeRoles.Player)
        {
            return;
        }

        SendLobbyCommand(LobbyVerbs.Start);
    }

    /// <summary>取消读循环并释放连接；可重复调用。</summary>
    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        AttachRoomList(null);
        _cts.Cancel();

        // 与发布共用同一把锁：连接与两个任务要么一起取走，要么留给尚未发布的加入续延自行归还。
        IConnection? connection;
        Task? readTask;
        Task? heartbeatTask;
        lock (_lifecycleGate)
        {
            connection = _connection;
            readTask = _readTask;
            heartbeatTask = _heartbeatTask;
            _connection = null;
            _readTask = null;
            _heartbeatTask = null;
        }

        if (connection is not null)
        {
            await connection.DisposeAsync().ConfigureAwait(false);
        }

        if (readTask is not null)
        {
            try
            {
                await readTask.ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
            }
        }

        if (heartbeatTask is not null)
        {
            try
            {
                await heartbeatTask.ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
            }
        }

        _heartbeat.Forget(HeartbeatConnectionId);
        _cts.Dispose();
        _sendGate.Dispose();
    }

    /// <summary>直连候选：单端点、本机版本常量、空房间码、16 字节房间身份。</summary>
    private static RoomCandidate CreateDirectCandidate(LanJoinOptions options)
    {
        IPEndPoint endPoint = options.EndPoint;
        return new RoomCandidate(
            endPoint,
            LanHostOptions.SingleRoomCode,
            DirectRoomName,
            string.Empty,
            0,
            4,
            (ushort)options.GamePort,
            ProtocolVersion.Value,
            RulesVersion.Value,
            ReadOnlyMemory<byte>.Empty,
            DefaultTickRate,
            false,
            false,
            true,
            string.Empty,
            TimeProvider.System.GetTimestamp())
        {
            RoomId = RandomNumberGenerator.GetBytes(16),
            EndPoints = new[] { endPoint },
        };
    }

    /// <summary>房间列表的加入意图：转成一次异步加入，结果回写列表。</summary>
    private void OnJoinRequested(RoomCandidate candidate, string password) =>
        _ = JoinFromRoomListAsync(candidate, password);

    private async Task JoinFromRoomListAsync(RoomCandidate candidate, string password)
    {
        RoomJoinResult result;
        try
        {
            result = await JoinCandidateAsync(candidate, password, _token).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            return;
        }
        catch (Exception exception)
        {
            GD.PrintErr("加入失败：" + exception.Message);
            result = new RoomJoinResult(RoomJoinStatus.Failed, null, 0, exception.Message, 0, null);
        }

        RoomList? roomList = _roomList;
        if (roomList is null)
        {
            return;
        }

        bool welcome = result.Status == RoomJoinStatus.Joined;
        string? reason = welcome ? null : Describe(result);
        Callable.From(() => roomList.OnConnectResult(welcome, reason)).CallDeferred();
    }

    /// <summary>三态结果的中文文案，只上界面不上线。</summary>
    private static string Describe(RoomJoinResult result) => result.Status switch
    {
        RoomJoinStatus.Rejected => "连接被拒绝（原因 " + result.RejectReason.ToString() + "）",
        RoomJoinStatus.Failed => string.IsNullOrWhiteSpace(result.FailureReason)
            ? "连接失败"
            : "连接失败：" + result.FailureReason,
        _ => "已加入房间",
    };

    /// <summary>直写一条大厅命令帧；未加入或连接已关时只打一行错误、不抛。</summary>
    private void SendLobbyCommand(byte verb)
    {
        IConnection? connection = _connection;
        if (connection is null || !connection.IsOpen)
        {
            GD.PrintErr("尚未加入房间，大厅命令未发送。");
            return;
        }

        byte[] frame = new byte[FrameCodec.HeaderBytes + CommandPayloadBytes];
        long clientSeq = Interlocked.Increment(ref _clientSeq);
        int written = FrameCodec.WriteCommand(frame, new CommandMessage(0, clientSeq, verb, 0, 0));
        _ = SendFrameAsync(frame, written);
    }

    /// <summary>写任务串行化：一条连接同时只有一个写者（TcpConnection 的并发契约）。</summary>
    private async Task SendFrameAsync(byte[] frame, int length)
    {
        IConnection? connection = _connection;
        if (connection is null)
        {
            return;
        }

        // 取闸门也在 try 内：释放瞬间的 ObjectDisposedException 走同一条静默失败路径，
        // 且只有真正拿到闸门才 Release（U6-r2-3）。
        bool acquired = false;
        try
        {
            await _sendGate.WaitAsync().ConfigureAwait(false);
            acquired = true;
            if (connection.IsOpen)
            {
                await connection.SendAsync(frame.AsMemory(0, length), _token).ConfigureAwait(false);
            }
        }
        catch (Exception exception) when (IsTransportFailure(exception))
        {
        }
        finally
        {
            if (acquired)
            {
                _sendGate.Release();
            }
        }
    }

    /// <summary>后台读循环：Batch 只推进 Ack，Sync kind 4 更新大厅态，Ping 回 Pong。</summary>
    private async Task ReadLoopAsync(IConnection connection, CancellationToken cancellationToken)
    {
        byte[] buffer = new byte[FrameCodec.MaxFrameBytes + FrameCodec.LengthPrefixBytes];
        try
        {
            while (!cancellationToken.IsCancellationRequested)
            {
                FrameReadStatus status = await connection.ReadFrameAsync(buffer, cancellationToken)
                    .ConfigureAwait(false);
                if (status != FrameReadStatus.Frame)
                {
                    break;
                }

                int declaredLength = (int)BinaryPrimitives.ReadUInt32LittleEndian(buffer);
                if (!FrameCodec.TryReadFrame(
                        buffer.AsSpan(0, FrameCodec.LengthPrefixBytes + declaredLength),
                        out byte type,
                        out ReadOnlySpan<byte> payload))
                {
                    break;
                }

                // 任何有效帧都刷新入站计时：与宿主 LastFrameTimestamp 同一口径，供 15s 判死。
                Volatile.Write(ref _lastInboundTimestamp, _clock.GetTimestamp());

                switch (type)
                {
                    case FrameTypes.Sync:
                        HandleSync(payload);
                        break;

                    case FrameTypes.Batch:
                        HandleBatch(payload);
                        break;

                    case FrameTypes.Ping:
                        await SendPongAsync(connection, cancellationToken).ConfigureAwait(false);
                        break;

                    // Pong 由本端 Ping 触发，只刷新上面的入站计时，不回帧。
                    case FrameTypes.Pong:
                        break;

                    case FrameTypes.Reject:
                        if (payload.Length >= 1)
                        {
                            Rejected?.Invoke(payload[0]);
                        }

                        return;

                    default:
                        break;
                }
            }
        }
        catch (Exception exception) when (IsTransportFailure(exception))
        {
        }
        finally
        {
            Closed?.Invoke();
        }
    }

    /// <summary>Sync：只解析 kind 4（5 字节大厅态），其余 kind 由后续档位消费。</summary>
    private void HandleSync(ReadOnlySpan<byte> payload)
    {
        if (payload.Length != 1 + LobbyStatePayload.PayloadBytes || payload[0] != SyncKinds.Lobby)
        {
            return;
        }

        var lobby = new LobbyStatePayload(payload[1], payload[2], payload[3], payload[4], payload[5]);
        Lobby = lobby;
        LobbyChanged?.Invoke(lobby);
    }

    /// <summary>
    /// Batch：按 <c>seqBase + count - 1</c> 推进 Ack，不解析子帧（牌桌归后续档位）。
    /// 布局见 protocol §3：<c>tick i64 [0..8)</c>、<c>seqBase i64 [8..16)</c>、<c>count u16 [16..18)</c>、子帧自 18 起，无额外前缀。
    /// </summary>
    private void HandleBatch(ReadOnlySpan<byte> payload)
    {
        if (payload.Length < BatchHeaderBytes)
        {
            return;
        }

        long seqBase = BinaryPrimitives.ReadInt64LittleEndian(payload[8..]);
        ushort count = BinaryPrimitives.ReadUInt16LittleEndian(payload[16..]);
        if (count == 0)
        {
            return;
        }

        long lastSeq = seqBase + count - 1;
        if (lastSeq <= Volatile.Read(ref _lastAckSeq))
        {
            return;
        }

        Volatile.Write(ref _lastAckSeq, lastSeq);
        byte[] frame = new byte[FrameCodec.HeaderBytes + sizeof(long)];
        int written = FrameCodec.WriteAck(frame, lastSeq);
        _ = SendFrameAsync(frame, written);
    }

    /// <summary>
    /// 客户端心跳（protocol §3、S7）：与宿主同一套 <see cref="HeartbeatMonitor"/> 计时，本类只提供轮询节拍与 I/O。
    /// 每 <see cref="HeartbeatMonitor.PingIntervalMilliseconds"/> 取一拍动作：到点发 C→S <c>Ping</c>；
    /// 15s 无有效入站帧与宿主同口径判死并关闭连接。
    /// </summary>
    private async Task HeartbeatLoopAsync(IConnection connection, CancellationToken cancellationToken)
    {
        try
        {
            while (!cancellationToken.IsCancellationRequested)
            {
                await Task.Delay(HeartbeatInterval, _clock, cancellationToken).ConfigureAwait(false);
                HeartbeatAction action = _heartbeat.Next(
                    HeartbeatConnectionId,
                    Volatile.Read(ref _lastInboundTimestamp));
                if (action == HeartbeatAction.Dead)
                {
                    connection.Close("heartbeat-timeout");
                    return;
                }

                if (action == HeartbeatAction.Ping)
                {
                    await SendPingAsync(connection, cancellationToken).ConfigureAwait(false);
                }
            }
        }
        catch (Exception exception) when (IsTransportFailure(exception))
        {
        }
    }

    /// <summary>C→S 心跳：Ping 无 payload（protocol §3），回帧 Pong 由宿主负责。</summary>
    private async Task SendPingAsync(IConnection connection, CancellationToken cancellationToken)
    {
        byte[] frame = new byte[FrameCodec.HeaderBytes];
        int written = FrameCodec.WritePing(frame);
        await SendControlFrameAsync(connection, frame, written, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>心跳应答：Ping 的 payload 为空，回一帧 Pong（T-2 §4 的 15s 判死口径）。</summary>
    private async Task SendPongAsync(IConnection connection, CancellationToken cancellationToken)
    {
        byte[] frame = new byte[FrameCodec.HeaderBytes];
        int written = SyncEncoder.WritePong(frame);
        await SendControlFrameAsync(connection, frame, written, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>控制帧（Ping/Pong）串行写出：与命令帧共用写闸，连接已关时静默。</summary>
    private async Task SendControlFrameAsync(
        IConnection connection,
        byte[] frame,
        int length,
        CancellationToken cancellationToken)
    {
        await _sendGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (connection.IsOpen)
            {
                await connection.SendAsync(frame.AsMemory(0, length), cancellationToken).ConfigureAwait(false);
            }
        }
        catch (Exception exception) when (IsTransportFailure(exception))
        {
        }
        finally
        {
            _sendGate.Release();
        }
    }

    /// <summary>传输层可静默的失败：连接被对端或本端关闭。</summary>
    private static bool IsTransportFailure(Exception exception) =>
        exception is IOException or SocketException or ObjectDisposedException or OperationCanceledException;
}