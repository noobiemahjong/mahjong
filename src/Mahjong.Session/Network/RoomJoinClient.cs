using System.Buffers.Binary;
using System.Net;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Text;
using Mahjong.Core.Content;
using Mahjong.Core.Protocol;
using Mahjong.Session.Network.Discovery;

namespace Mahjong.Session.Network;

/// <summary>加入结果的三态（CR-M2T2-18）：已握手、被 Reject、连接/握手失败。</summary>
public enum RoomJoinStatus : byte
{
    /// <summary>收到 Welcome，连接可继续用于对局。</summary>
    Joined = 0,

    /// <summary>服务端回了 Reject，连接已关闭。</summary>
    Rejected = 1,

    /// <summary>端点全部失败、版本不兼容或没有端点可试。</summary>
    Failed = 2,
}

/// <summary>
/// 客户端加入请求：Hello 的业务字段。协议/规则版本与内容哈希取本机常量，首次连接的 token 恒为全 0。
/// </summary>
/// <param name="Name">玩家名。</param>
/// <param name="Password">房间密码；无密码为空串。</param>
/// <param name="AvatarId">头像 id。</param>
/// <param name="Role">0 玩家 / 1 观战。</param>
/// <param name="PlayerToken">重连时携带的原 32 字节 playerToken；首次加入为 null（发送全 0）。</param>
/// <param name="VoiceGender">语音性别：0 女声 / 1 男声。</param>
public sealed record RoomJoinRequest(
    string Name = "",
    string Password = "",
    ushort AvatarId = 0,
    byte Role = HandshakeRoles.Player,
    ReadOnlyMemory<byte>? PlayerToken = null,
    byte VoiceGender = VoiceGenders.Female);

/// <summary>
/// 加入结果：三态之一；<see cref="Joined"/> 时 <see cref="Welcome"/> 与 <see cref="Connection"/> 非空，
/// 连接所有权交给调用方（U6），失败态内部已释放连接。
/// </summary>
/// <param name="Status">三态。</param>
/// <param name="Welcome">加入成功时的 Welcome。</param>
/// <param name="RejectReason">被拒时的 reason。</param>
/// <param name="FailureReason">失败原因（人类可读，不上线）。</param>
/// <param name="Attempts">实际尝试过的端点数。</param>
/// <param name="Connection">加入成功时的活动连接；其余状态为 null。</param>
public sealed record RoomJoinResult(
    RoomJoinStatus Status,
    WelcomeMessage? Welcome,
    byte RejectReason,
    string? FailureReason,
    int Attempts,
    IConnection? Connection)
{
    internal static RoomJoinResult Joined(WelcomeMessage welcome, IConnection connection, int attempts) =>
        new(RoomJoinStatus.Joined, welcome, 0, null, attempts, connection);

    internal static RoomJoinResult Rejected(byte reason, int attempts) =>
        new(RoomJoinStatus.Rejected, null, reason, null, attempts, null);

    internal static RoomJoinResult Failed(string reason, int attempts) =>
        new(RoomJoinStatus.Failed, null, 0, reason, attempts, null);
}

/// <summary>
/// 客户端加入路径（D-M2-31、CR-M2T2-18）：按 <c>RoomCandidate.EndPoints</c> 顺序尝试，
/// 单端点 2s、总 5s、首个 Welcome 即定；<c>Compatible = false</c> 不发起；空 <c>EndPoints</c> 回退
/// <see cref="RoomCandidate.EndPoint"/>；<c>RoomCode</c> 回填 Hello。
/// <c>EndPoints</c> 是发现来源端点（IP + UDP 发现端口），TCP 加入端口取 <see cref="RoomCandidate.GamePort"/>，
/// 为 0 时回退端点端口。
/// 单端点/总预算由调用方经 <see cref="ITransport.ConnectAsync"/> 的连接超时施加，剩余预算按
/// 「失败尝试最多花掉自己的预算」扣减，因此总尝试时间不超过 5s。
/// </summary>
public sealed class RoomJoinClient
{
    /// <summary>单端点预算：2 秒。</summary>
    public static readonly TimeSpan EndpointTimeout = TimeSpan.FromSeconds(2);

    /// <summary>整次加入的总预算：5 秒。</summary>
    public static readonly TimeSpan TotalTimeout = TimeSpan.FromSeconds(5);

    /// <summary>握手期收到大厅 Closed 状态的终局失败原因（不再重试其它端点）。</summary>
    public const string RoomClosedReason = "room-closed";

    private readonly ITransport _transport;
    private readonly Func<Uri, TimeSpan, CancellationToken, ValueTask<IConnection>> _webSocketConnector;
    private readonly TimeProvider _clock;
    private ReadOnlyMemory<byte>? _contentHash;

    /// <summary>创建加入客户端。</summary>
    /// <param name="transport">连接实现；生产用 <see cref="TcpTransport"/>，测试可注入。</param>
    /// <param name="clock">时间源，只用于测量每次失败尝试实际耗时；不读墙钟。</param>
    /// <param name="contentHash">本机内容哈希 32 字节；省略时首次加入时从 <see cref="ContentPaths"/> 懒加载。</param>
    /// <param name="webSocketConnector">可选的 WebSocket 连接器；省略时用 <see cref="WebSocketClientTransport.ConnectAsync"/>。</param>
    /// <exception cref="ArgumentNullException"><paramref name="transport"/> 或 <paramref name="clock"/> 为 null。</exception>
    /// <exception cref="ArgumentException"><paramref name="contentHash"/> 非 null 但不是 32 字节。</exception>
    public RoomJoinClient(
        ITransport transport,
        TimeProvider clock,
        ReadOnlyMemory<byte>? contentHash = null,
        Func<Uri, TimeSpan, CancellationToken, ValueTask<IConnection>>? webSocketConnector = null)
    {
        ArgumentNullException.ThrowIfNull(transport);
        ArgumentNullException.ThrowIfNull(clock);
        _transport = transport;
        _webSocketConnector = webSocketConnector ?? WebSocketClientTransport.ConnectAsync;
        _clock = clock;
        if (contentHash is { } hash)
        {
            if (hash.Length != HandshakeCodec.ContentHashBytes)
            {
                throw new ArgumentException($"contentHash 必须 {HandshakeCodec.ContentHashBytes} 字节。", nameof(contentHash));
            }

            _contentHash = hash;
        }
    }

    /// <summary>
    /// 依候选的房间端点顺序加入，首个 Welcome 即返回；被 Reject 视为终局不再试下一个端点。
    /// </summary>
    /// <param name="candidate">发现/手输得到的房间候选，提供端点与回填的房间码。</param>
    /// <param name="request">Hello 业务字段。</param>
    /// <param name="cancellationToken">外部取消令牌；取消原样抛出。</param>
    /// <returns>加入三态；<see cref="RoomJoinStatus.Joined"/> 时连接所有权交给调用方。</returns>
    /// <exception cref="ArgumentNullException"><paramref name="candidate"/> 或 <paramref name="request"/> 为 null。</exception>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="request"/> 的 role 不是 0/1。</exception>
    /// <exception cref="OperationCanceledException"><paramref name="cancellationToken"/> 已取消。</exception>
    /// <exception cref="ContentLoadException">省略 contentHash 且懒加载内容失败。</exception>
    public async Task<RoomJoinResult> JoinAsync(
        RoomCandidate candidate,
        RoomJoinRequest request,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(candidate);
        ArgumentNullException.ThrowIfNull(request);
        if (request.Role != HandshakeRoles.Player && request.Role != HandshakeRoles.Spectator)
        {
            throw new ArgumentOutOfRangeException(nameof(request), request.Role, "role 必须是 0（玩家）或 1（观战）。");
        }

        if (!candidate.Compatible)
        {
            return RoomJoinResult.Failed("incompatible", 0);
        }

        if (candidate.WebSocketUri is { } wsUri)
        {
            try
            {
                return await AttemptWithConnectorAsync(
                    token => _webSocketConnector(wsUri, TotalTimeout, token),
                    candidate,
                    request,
                    TotalTimeout,
                    attempts: 1,
                    cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex) when (ex is TimeoutException
                or SocketException
                or WebSocketException
                or IOException
                or OperationCanceledException
                or ObjectDisposedException
                or AttemptFailedException)
            {
                return RoomJoinResult.Failed(ex.Message, attempts: 1);
            }
        }

        IReadOnlyList<IPEndPoint> endpoints = ResolveJoinEndPoints(candidate);

        TimeSpan remaining = TotalTimeout;
        int attempts = 0;
        string lastFailure = "no-endpoint-reachable";

        foreach (IPEndPoint endPoint in endpoints)
        {
            if (remaining <= TimeSpan.Zero)
            {
                break;
            }

            TimeSpan attemptTimeout = remaining < EndpointTimeout ? remaining : EndpointTimeout;
            attempts++;
            long startedTimestamp = _clock.GetTimestamp();
            try
            {
                return await AttemptWithConnectorAsync(
                    token => _transport.ConnectAsync(endPoint, attemptTimeout, token),
                    candidate,
                    request,
                    attemptTimeout,
                    attempts,
                    cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex) when (ex is TimeoutException
                or SocketException
                or WebSocketException
                or IOException
                or OperationCanceledException
                or ObjectDisposedException
                or AttemptFailedException)
            {
                lastFailure = ex.Message;
            }

            // 失败尝试按「最多花掉本次预算」记账：快速失败也不会把总时长放大到 5s 之外。
            TimeSpan elapsed = _clock.GetElapsedTime(startedTimestamp);
            remaining -= elapsed > attemptTimeout ? elapsed : attemptTimeout;
        }

        return RoomJoinResult.Failed(lastFailure, attempts);
    }

    /// <summary>
    /// 把候选的来源端点换算成 TCP 加入目标：IP 取端点地址，端口取 <see cref="RoomCandidate.GamePort"/>
    /// （为 0 时回退端点端口），换算后按地址去重并保留首次出现的顺序。
    /// </summary>
    /// <param name="candidate">发现或手输得到的候选。</param>
    /// <returns>去重后的加入目标；恒非空。</returns>
    private static IReadOnlyList<IPEndPoint> ResolveJoinEndPoints(RoomCandidate candidate)
    {
        IReadOnlyList<IPEndPoint> sources = candidate.EndPoints is { Count: > 0 } discovered
            ? discovered
            : [candidate.EndPoint];

        int gamePort = candidate.GamePort;
        List<IPEndPoint> targets = new(sources.Count);
        foreach (IPEndPoint source in sources)
        {
            IPEndPoint target = gamePort != 0 ? new IPEndPoint(source.Address, gamePort) : source;
            if (!targets.Contains(target))
            {
                targets.Add(target);
            }
        }

        return targets;
    }

    private async Task<RoomJoinResult> AttemptWithConnectorAsync(
        Func<CancellationToken, ValueTask<IConnection>> connect,
        RoomCandidate candidate,
        RoomJoinRequest request,
        TimeSpan timeout,
        int attempts,
        CancellationToken cancellationToken)
    {
        using CancellationTokenSource deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(timeout);
        IConnection? connection = null;
        try
        {
            connection = await connect(deadline.Token).ConfigureAwait(false);
            await connection.SendAsync(CreateHelloFrame(candidate, request), deadline.Token).ConfigureAwait(false);

            byte[] buffer = new byte[FrameCodec.MaxFrameBytes + FrameCodec.LengthPrefixBytes];
            while (true)
            {
                FrameReadStatus status = await connection.ReadFrameAsync(buffer, deadline.Token).ConfigureAwait(false);
                if (status == FrameReadStatus.Closed)
                {
                    throw new AttemptFailedException("closed-before-welcome");
                }

                if (status == FrameReadStatus.Malformed)
                {
                    throw new AttemptFailedException("malformed-handshake-frame");
                }

                int declaredLength = (int)BinaryPrimitives.ReadUInt32LittleEndian(buffer);
                if (!FrameCodec.TryReadFrame(
                        buffer.AsSpan(0, FrameCodec.LengthPrefixBytes + declaredLength),
                        out byte type,
                        out ReadOnlySpan<byte> framePayload))
                {
                    throw new AttemptFailedException("malformed-handshake-frame");
                }

                if (type == FrameTypes.Reject)
                {
                    byte reason = HandshakeReader.TryReadReject(framePayload, out byte parsed) ? parsed : byte.MaxValue;
                    IConnection rejected = connection;
                    connection = null;
                    await rejected.DisposeAsync().ConfigureAwait(false);
                    return RoomJoinResult.Rejected(reason, attempts);
                }

                if (type == FrameTypes.Sync
                    && framePayload.Length >= SyncEncoder.KindBytes + LobbyStatePayload.PayloadBytes
                    && framePayload[0] == SyncKinds.Lobby
                    && framePayload[1] == LobbyStates.Closed)
                {
                    IConnection closed = connection;
                    connection = null;
                    await closed.DisposeAsync().ConfigureAwait(false);
                    return RoomJoinResult.Failed(RoomClosedReason, attempts);
                }

                if (type != FrameTypes.Welcome)
                {
                    continue;
                }

                if (!HandshakeReader.TryReadWelcome(framePayload, out WelcomeMessage welcome))
                {
                    throw new AttemptFailedException("malformed-welcome");
                }

                IConnection joined = connection;
                connection = null;
                return RoomJoinResult.Joined(welcome, joined, attempts);
            }
        }
        finally
        {
            if (connection is not null)
            {
                await connection.DisposeAsync().ConfigureAwait(false);
            }
        }
    }

    private byte[] CreateHelloFrame(RoomCandidate candidate, RoomJoinRequest request)
    {
        byte[] playerToken = new byte[HandshakeCodec.PlayerTokenBytes];
        if (request.PlayerToken is { } token)
        {
            if (token.Length != HandshakeCodec.PlayerTokenBytes)
            {
                throw new ArgumentException(
                    $"playerToken 必须 {HandshakeCodec.PlayerTokenBytes} 字节。",
                    nameof(request));
            }

            token.Span.CopyTo(playerToken);
        }

        HelloMessage hello = new(
            ProtocolVersion.Value,
            RulesVersion.Value,
            ResolveContentHash().ToArray(),
            playerToken,
            request.Role,
            candidate.RoomCode,
            request.Password,
            request.Name,
            request.AvatarId,
            request.VoiceGender);

        int payloadBytes = HandshakeCodec.MinHelloPayloadBytes
            + Encoding.UTF8.GetByteCount(candidate.RoomCode)
            + Encoding.UTF8.GetByteCount(request.Password)
            + Encoding.UTF8.GetByteCount(request.Name);
        byte[] frame = new byte[FrameCodec.HeaderBytes + payloadBytes];
        int written = HandshakeCodec.WriteHello(frame, hello);
        return written == frame.Length ? frame : frame[..written];
    }

    private ReadOnlyMemory<byte> ResolveContentHash()
    {
        if (_contentHash is { } supplied)
        {
            return supplied;
        }

        ReadOnlyMemory<byte> loaded = ContentCatalog.Load(ContentPaths.Resolve()).ContentHash;
        _contentHash = loaded;
        return loaded;
    }

    /// <summary>端点内可重试的失败（读帧中断、坏帧、握手未完成就断开）；换下一个端点继续。</summary>
    private sealed class AttemptFailedException : Exception
    {
        internal AttemptFailedException(string message)
            : base(message)
        {
        }
    }
}
