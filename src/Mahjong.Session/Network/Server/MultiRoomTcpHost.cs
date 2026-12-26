using System.Buffers;
using System.Buffers.Binary;
using System.Net;
using System.Security.Cryptography;
using Mahjong.Core.Protocol;

namespace Mahjong.Session.Network;

/// <summary>
/// 单端口多房间 TCP 宿主：监听一个游戏端口，预读首帧 <c>Hello</c> 校验版本三元组并按 <c>roomCode</c>
/// 路由到对应房间的 <see cref="TcpSessionHost"/>；单泵线程按 <c>1/TickRate</c> 调用 <see cref="RoomManager.PumpAll"/>。
/// </summary>
public sealed class MultiRoomTcpHost : IAsyncDisposable
{
    /// <summary>多房间服务端主泵线程名。</summary>
    internal const string PumpThreadName = "server-session-host";

    private const int StopJoinMilliseconds = 5000;

    private readonly RoomManager _rooms;
    private readonly TimeProvider _clock;
    private readonly Action<string> _log;
    private readonly TcpTransport _transport = new();
    private readonly CancellationTokenSource _acceptCts = new();
    private readonly ManualResetEventSlim _tickGate = new(false);
    private readonly object _stopGate = new();
    private Thread? _pumpThread;
    private Task? _acceptTask;
    private int _port;
    private bool _bound;
    private int _started;
    private int _stopping;
    private bool _stopCompleted;
    private int _disposed;

    /// <summary>创建单端口多房间 TCP 宿主。</summary>
    public MultiRoomTcpHost(RoomManager rooms, TimeProvider clock, Action<string> log)
    {
        ArgumentNullException.ThrowIfNull(rooms);
        ArgumentNullException.ThrowIfNull(clock);
        ArgumentNullException.ThrowIfNull(log);
        _rooms = rooms;
        _clock = clock;
        _log = log;
    }

    /// <summary>监听端口；<see cref="Bind"/> 前为 0。</summary>
    public int Port => _port;

    private int TickRate => Math.Max(1, _rooms.Options.TickRate);

    /// <summary>绑定监听端口（0 表示由系统分配）。</summary>
    public void Bind(int port)
    {
        if (port is < 0 or > 65535)
        {
            throw new ArgumentOutOfRangeException(nameof(port), port, "端口必须在 0–65535。");
        }

        if (_bound)
        {
            throw new InvalidOperationException("多房间宿主已绑定。");
        }

        _transport.Bind(new IPEndPoint(IPAddress.Any, port));
        if (_transport.LocalEndPoint is IPEndPoint bound)
        {
            _port = bound.Port;
        }

        _bound = true;
    }

    /// <summary>启动接受循环与单泵线程。</summary>
    public void Start()
    {
        if (!_bound)
        {
            throw new InvalidOperationException("先调用 Bind 再 Start。");
        }

        if (Volatile.Read(ref _stopping) != 0)
        {
            throw new InvalidOperationException("多房间宿主已停止。");
        }

        if (Interlocked.Exchange(ref _started, 1) != 0)
        {
            throw new InvalidOperationException("多房间宿主已启动。");
        }

        CancellationToken token = _acceptCts.Token;
        _acceptTask = Task.Run(() => AcceptLoopAsync(token));
        Thread thread = new(PumpLoop)
        {
            Name = PumpThreadName,
            IsBackground = true,
        };
        _pumpThread = thread;
        thread.Start();
    }

    /// <summary>在不绑定 TCP 监听端口的情况下启动单泵线程（供纯 HTTP/WebSocket 单端口模式使用）。</summary>
    public void StartWithoutTcp()
    {
        if (Volatile.Read(ref _stopping) != 0)
        {
            throw new InvalidOperationException("多房间宿主已停止。");
        }

        if (Interlocked.Exchange(ref _started, 1) != 0)
        {
            throw new InvalidOperationException("多房间宿主已启动。");
        }

        Thread thread = new(PumpLoop)
        {
            Name = PumpThreadName,
            IsBackground = true,
        };
        _pumpThread = thread;
        thread.Start();
    }

    /// <summary>
    /// 接管一条由外部传输层（如 ASP.NET Core WebSocket <c>/ws</c>）建立的未握手连接，
    /// 复用与 TCP 相同的首帧 <c>Hello</c> 校验与房间路由。
    /// </summary>
    /// <param name="connection">未握手的连接；宿主未运行或已停止时立即关闭并返回 <c>false</c>。</param>
    /// <returns>是否已受理并投递路由。</returns>
    public bool AcceptExternalConnection(IConnection connection)
    {
        ArgumentNullException.ThrowIfNull(connection);
        if (Volatile.Read(ref _started) == 0
            || Volatile.Read(ref _stopping) != 0
            || Volatile.Read(ref _disposed) != 0)
        {
            connection.Close("host-stopped");
            return false;
        }

        CancellationToken token = _acceptCts.Token;
        _ = Task.Run(() => RouteConnectionAsync(connection, token), CancellationToken.None);
        return true;
    }

    /// <summary>手动推进一拍所有房间（单测用）。</summary>
    public void Pump() => _rooms.PumpAll();

    /// <summary>停止接受与泵线程；可重复调用。</summary>
    public void Stop()
    {
        lock (_stopGate)
        {
            if (_stopCompleted)
            {
                return;
            }

            Volatile.Write(ref _stopping, 1);
            _tickGate.Set();
            try
            {
                _acceptCts.Cancel();
            }
            catch (ObjectDisposedException)
            {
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
                }
            }

            ReleaseListener();

            Thread? pumpThread = _pumpThread;
            if (pumpThread is not null && pumpThread != Thread.CurrentThread)
            {
                if (!pumpThread.Join(StopJoinMilliseconds))
                {
                    _log($"multi-room-host: pump thread did not stop within {StopJoinMilliseconds}ms");
                }
            }

            _stopCompleted = true;
        }
    }

    /// <summary>停止并释放资源；可重复调用。</summary>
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

    private void ReleaseListener() => _transport.DisposeAsync().AsTask().GetAwaiter().GetResult();

    private void PumpLoop()
    {
        long interval = Math.Max(1, _clock.TimestampFrequency / TickRate);
        long nextTick = _clock.GetTimestamp();
        try
        {
            while (Volatile.Read(ref _stopping) == 0)
            {
                _rooms.PumpAll();
                nextTick += interval;
                long now = _clock.GetTimestamp();
                long remaining = nextTick - now;
                if (remaining <= 0)
                {
                    nextTick = now;
                    continue;
                }

                int waitMs = (int)Math.Clamp(
                    Math.Ceiling(remaining * 1000.0 / _clock.TimestampFrequency),
                    1,
                    StopJoinMilliseconds);
                _tickGate.Wait(waitMs);
            }
        }
        catch (Exception ex)
        {
            _log($"multi-room-host: pump stopped on {ex.GetType().Name}: {ex.Message}");
            Volatile.Write(ref _stopping, 1);
            try
            {
                _acceptCts.Cancel();
            }
            catch (ObjectDisposedException)
            {
            }
        }
    }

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
                if (!token.IsCancellationRequested)
                {
                    _log($"multi-room-host: accept stopped on {ex.GetType().Name}: {ex.Message}");
                }

                return;
            }

            if (Volatile.Read(ref _stopping) != 0 || token.IsCancellationRequested)
            {
                connection.Close("host-stopped");
                return;
            }

            _ = Task.Run(() => RouteConnectionAsync(connection, token), CancellationToken.None);
        }
    }

    private async Task RouteConnectionAsync(IConnection connection, CancellationToken hostToken)
    {
        int timeoutSeconds = Math.Max(1, _rooms.Options.HandshakeTimeoutSeconds);
        using var timeoutCts = new CancellationTokenSource(TimeSpan.FromSeconds(timeoutSeconds), _clock);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(hostToken, timeoutCts.Token);
        byte[] buffer = ArrayPool<byte>.Shared.Rent(FrameCodec.MaxFrameBytes + FrameCodec.LengthPrefixBytes);
        bool handedOff = false;
        try
        {
            FrameReadStatus status = await connection.ReadFrameAsync(buffer, linked.Token).ConfigureAwait(false);
            if (status != FrameReadStatus.Frame)
            {
                connection.Close(status == FrameReadStatus.Closed ? "peer-closed" : "malformed-frame");
                return;
            }

            int declaredLength = (int)BinaryPrimitives.ReadUInt32LittleEndian(buffer);
            int frameLength = FrameCodec.LengthPrefixBytes + declaredLength;
            if (!FrameCodec.TryReadFrame(buffer.AsSpan(0, frameLength), out byte frameType, out ReadOnlySpan<byte> payload))
            {
                connection.Close("malformed-frame");
                return;
            }

            if (frameType != FrameTypes.Hello || !HandshakeCodec.TryReadHello(payload, out HelloMessage hello))
            {
                connection.Close(frameType != FrameTypes.Hello ? "unexpected-frame" : "malformed-hello");
                return;
            }

            // 按协议顺序先做版本三元组校验（protocol → rules → contentHash），不匹配直接 Reject。
            byte? versionReject = CheckVersionTuple(hello, _rooms.Content.ContentHash.Span);
            if (versionReject.HasValue)
            {
                await SendRejectAndCloseAsync(connection, versionReject.Value, linked.Token).ConfigureAwait(false);
                return;
            }

            string normalizedCode = RoomCodeGenerator.Normalize(hello.RoomCode);
            ManagedRoom? room = normalizedCode.Length > 0 ? _rooms.Find(normalizedCode) : null;
            if (room is null)
            {
                await SendRejectAndCloseAsync(connection, RejectReasons.RoomNotFound, linked.Token).ConfigureAwait(false);
                return;
            }

            byte[] payloadCopy = payload.ToArray();
            if (!room.Host.EnqueueRoutedConnection(connection, frameType, payloadCopy))
            {
                await SendRejectAndCloseAsync(connection, RejectReasons.RoomNotFound, linked.Token).ConfigureAwait(false);
                return;
            }

            handedOff = true;
        }
        catch (OperationCanceledException)
        {
            connection.Close(timeoutCts.IsCancellationRequested ? "handshake-timeout" : "host-stopped");
        }
        catch (Exception ex)
        {
            if (!handedOff)
            {
                connection.Close($"route-failed:{ex.GetType().Name}");
            }
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    private static byte? CheckVersionTuple(in HelloMessage hello, ReadOnlySpan<byte> contentHash)
    {
        if (hello.ProtocolVersion != ProtocolVersion.Value)
        {
            return RejectReasons.Protocol;
        }

        if (hello.RulesVersion != RulesVersion.Value)
        {
            return RejectReasons.Rules;
        }

        if (!CryptographicOperations.FixedTimeEquals(hello.ContentHash, contentHash))
        {
            return RejectReasons.Content;
        }

        return null;
    }

    private static async Task SendRejectAndCloseAsync(IConnection connection, byte reason, CancellationToken token)
    {
        byte[] rejectFrame = new byte[FrameCodec.HeaderBytes + 1];
        int written = HandshakeCodec.WriteReject(rejectFrame, reason);
        try
        {
            await connection.SendAsync(rejectFrame.AsMemory(0, written), token).ConfigureAwait(false);
        }
        catch
        {
            // 对端提前断开时忽略写失败，仍按关闭收尾。
        }
        finally
        {
            if (connection is WebSocketConnection wsConnection)
            {
                await wsConnection.CloseGracefullyAsync($"route-reject:{reason}", token).ConfigureAwait(false);
            }
            else
            {
                connection.Close($"route-reject:{reason}");
            }
        }
    }
}
