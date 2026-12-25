using System.Buffers.Binary;
using System.Net.Sockets;
using Mahjong.Core.Flow;
using Mahjong.Core.Protocol;
using Mahjong.Session.Network;
using Mahjong.Session.Sync;

namespace Mahjong.Client.Network;

/// <summary>
/// 从网络读循环解码出的一批同构同步记录：保留批头权威 tick、起始流序号与还原后的 <see cref="SyncRecord"/> 数组。
/// </summary>
/// <param name="Tick">批次所属权威逻辑 tick。</param>
/// <param name="SeqBase">本批首条记录的视角流序号；<c>0</c> 表示带外 <see cref="SeatControlKind.UiAttachMode"/> 控制批。</param>
/// <param name="Records">批内还原后的同步记录数组。</param>
public readonly record struct ReceivedSyncBatch(long Tick, long SeqBase, SyncRecord[] Records);

/// <summary>
/// 已握手连接的唯一读循环与写出（M2.6 T-6）：一条 <see cref="IConnection"/> 只由本类读，
/// <c>SyncBatch</c> 经 <see cref="SyncBatchCodec"/> 直接解码为 <see cref="SyncRecord"/> 序列后进线程安全有界队列由主线程排空，
/// <c>Sync</c> 分发（kind 4 归大厅），<c>Ping</c> 回 <c>Pong</c>，<c>Pong</c> 只刷新入站计时。
/// 本类不持有 seq 状态：Ack 由 <see cref="NetworkSyncChannel"/> 严格连续校验后经 <see cref="SendAck"/> 发出。
/// 队列：主线程尚未开始排空前按交接 ring 计（<see cref="HandoffBatchCapacity"/> / 观战或重连 <see cref="SpectatorHandoffBatchCapacity"/> 批），
/// 开始排空后按实时队列计（<see cref="LiveBatchCapacity"/> 批）；溢出时只保留最后一批并置 <see cref="NeedsResync"/>，随后按失步关闭连接。
/// 坏帧（未知/截断/字段非法）按协议错误关闭，不写 stderr；事件在网络线程触发，订阅方自己回主线程。
/// </summary>
public sealed class LanConnection : IAsyncDisposable
{
    /// <summary>交接 ring 容量：主线程接管（首次排空）前最多缓存的批数。</summary>
    public const int HandoffBatchCapacity = 16;

    /// <summary>局中观战与重连交接容量：中途加入或重连会一次性收到从 seq 1 起的历史重放批，需容纳整场交接队列。</summary>
    public const int SpectatorHandoffBatchCapacity = 4096;

    /// <summary>实时队列容量：主线程开始排空后最多缓存的批数。</summary>
    public const int LiveBatchCapacity = 8;

    /// <summary>Sync 待消费队列容量；溢出丢最旧一帧（Sync 是幂等状态快照）。</summary>
    public const int SyncQueueCapacity = 8;

    /// <summary>失步关闭原因：队列溢出或通道层判定 seq 缺口/原语失配。</summary>
    public const string DesyncReason = "desync";

    /// <summary>坏帧关闭原因：帧布局或同步原语字段不合法。</summary>
    public const string ProtocolErrorReason = "protocol-error";

    /// <summary>心跳判死关闭原因。</summary>
    public const string HeartbeatTimeoutReason = "heartbeat-timeout";

    /// <summary>握手后收到 <c>Reject</c>：连接不可继续。</summary>
    public const string RejectedReason = "rejected";

    /// <summary>本端释放连接时的关闭原因。</summary>
    public const string DisposedReason = "disposed";

    /// <summary>观战视角的座位取值：协议里不在 0–3 的座位即观战（具体为 255）。</summary>
    private const byte SpectatorSeat = byte.MaxValue;

    /// <summary>Command payload 字节数：<c>i64 decisionId, i64 clientSeq, u8 verb, u16 slot, u16 cardId</c>。</summary>
    private const int CommandPayloadBytes = 21;

    /// <summary>本实例只持有一条连接，心跳登记号固定为 1（只在本监视器内去重，与宿主连接号无关）。</summary>
    private const long HeartbeatConnectionId = 1;

    /// <summary>心跳轮询节拍：直接取 <see cref="HeartbeatMonitor.PingIntervalMilliseconds"/>，不另设第二套计时语义。</summary>
    private static readonly TimeSpan HeartbeatInterval =
        TimeSpan.FromMilliseconds(HeartbeatMonitor.PingIntervalMilliseconds);

    private readonly IConnection _connection;
    private readonly WelcomeMessage _welcome;
    private readonly TimeProvider _clock = TimeProvider.System;
    private readonly CancellationTokenSource _cts = new();
    private readonly CancellationToken _token;
    private readonly HeartbeatMonitor _heartbeat;
    private readonly bool _isReconnect;
    private readonly SemaphoreSlim _sendGate = new(1, 1);
    private readonly object _queueGate = new();
    private readonly Queue<ReceivedSyncBatch> _batches = new();
    private readonly Queue<SyncEnvelope> _syncs = new();

    private Task? _readTask;
    private Task? _heartbeatTask;
    private long _clientSeq;
    private long _lastInboundTimestamp;
    private string? _closeReason;
    private int _started;
    private int _consumerStarted;
    private int _needsResync;
    private int _closedSignaled;
    private int _disposed;

    /// <summary>创建连接包装；构造只做校验与准备，必须再调用 <see cref="Start"/> 才开始读写。</summary>
    /// <param name="connection">已完成 <c>Welcome</c> 握手的活动连接；所有权归本实例。</param>
    /// <param name="welcome">握手结果：座位与 tick 率取它。</param>
    /// <param name="initialClientSeq">重连续发基准（上一连接已发出的最大 <c>clientSeq</c>，默认 0）。</param>
    /// <exception cref="ArgumentNullException"><paramref name="connection"/> 为 null。</exception>
    public LanConnection(IConnection connection, WelcomeMessage welcome, long initialClientSeq = 0)
    {
        ArgumentNullException.ThrowIfNull(connection);

        _connection = connection;
        _welcome = welcome;
        _isReconnect = initialClientSeq > 0;
        _clientSeq = Math.Max(0, initialClientSeq);
        _token = _cts.Token;
        _heartbeat = new HeartbeatMonitor(_clock);
        IsOmniscientSpectator = SelfSeat == SpectatorSeat && ReadOmniscientSetting(welcome.Settings);
    }

    private static bool ReadOmniscientSetting(IReadOnlyList<WelcomeSetting>? settings)
    {
        if (settings is null)
        {
            return false;
        }

        for (int index = 0; index < settings.Count; index++)
        {
            WelcomeSetting entry = settings[index];
            if (string.Equals(entry.Key, "omniscientSpectator", StringComparison.Ordinal))
            {
                return string.Equals(entry.Value, "1", StringComparison.Ordinal)
                    || string.Equals(entry.Value, "true", StringComparison.OrdinalIgnoreCase);
            }
        }

        return false;
    }

    /// <summary>读循环已结束；参数是关闭原因（<see cref="DesyncReason"/>/<see cref="ProtocolErrorReason"/> 等）。</summary>
    /// <remarks>在网络线程或关闭方线程触发；订阅方只做 <c>Callable.From(...).CallDeferred()</c>，不在此处读 UI。</remarks>
    public event Action<string>? Closed;

    /// <summary>收到 <c>Sync</c>：参数是 kind 与 kind 之后的载荷副本。在网络线程触发，订阅方自己回主线程。</summary>
    public event Action<byte, ReadOnlyMemory<byte>>? SyncReceived;

    /// <summary>本连接座位 0–3；观战为 255。</summary>
    public byte SelfSeat => _welcome.SelfSeat;

    /// <summary>是否为全知观战（<c>SelfSeat == 255</c> 且 <c>Welcome.Settings</c> 含 <c>omniscientSpectator=1</c>）。</summary>
    public bool IsOmniscientSpectator { get; }

    /// <summary>逻辑 tick 频率（Welcome 的 tickRate）。</summary>
    public int TickRate => _welcome.TickRate;

    /// <summary>底层连接是否仍可读写。</summary>
    public bool IsOpen => _connection.IsOpen;

    /// <summary>队列溢出置位；置位后连接按失步关闭。</summary>
    public bool NeedsResync => Volatile.Read(ref _needsResync) != 0;

    /// <summary>关闭原因；未关闭时为 null。</summary>
    public string? CloseReason => Volatile.Read(ref _closeReason);

    /// <summary>启动读循环与心跳轮询；只允许调用一次。</summary>
    /// <exception cref="InvalidOperationException">已启动过。</exception>
    public void Start()
    {
        if (Interlocked.Exchange(ref _started, 1) != 0)
        {
            throw new InvalidOperationException("连接已启动。");
        }

        _heartbeat.Register(HeartbeatConnectionId);
        Volatile.Write(ref _lastInboundTimestamp, _clock.GetTimestamp());
        _readTask = Task.Run(() => ReadLoopAsync(_token), _token);
        _heartbeatTask = Task.Run(() => HeartbeatLoopAsync(_token), _token);
    }

    /// <summary>当前已分配的最大 <c>clientSeq</c>（供重连后构造新连接延续单调序）。</summary>
    public long LastClientSeq => Volatile.Read(ref _clientSeq);

    /// <summary>最近一次收到任意有效入站帧的单调时钟戳（<see cref="TimeProvider.GetTimestamp"/>）。</summary>
    public long LastInboundTimestamp => Volatile.Read(ref _lastInboundTimestamp);

    /// <summary>下一个客户端序号：单调递增，只用于 <c>Command.clientSeq</c>。</summary>
    /// <returns>新的 clientSeq。</returns>
    public long NextClientSeq() => Interlocked.Increment(ref _clientSeq);

    /// <summary>发送重连 Resume 帧（<c>playerToken 32B + lastAckSeq i64</c>）；写失败静默。</summary>
    /// <param name="playerToken">服务端在 <c>Welcome</c> 颁发的 32 字节 token 原文。</param>
    /// <param name="lastAckSeq">客户端最后应用的 seq（只作诊断，服务端恒从 1 重放）。</param>
    /// <param name="cancellationToken">外部取消令牌。</param>
    /// <returns>写出完成的任务。</returns>
    public Task SendResumeAsync(ReadOnlyMemory<byte> playerToken, long lastAckSeq, CancellationToken cancellationToken)
    {
        byte[] frame = new byte[FrameCodec.HeaderBytes + HandshakeCodec.PlayerTokenBytes + sizeof(long)];
        int written = HandshakeCodec.WriteResume(frame, new ResumeMessage(playerToken.ToArray(), lastAckSeq));
        return SendFrameAsync(frame, written, cancellationToken);
    }

    /// <summary>发送对局命令（payload 21 字节，无 seat）；写失败静默，不上抛。</summary>
    /// <param name="decisionId">应答的同构决策点编号。</param>
    /// <param name="clientSeq">客户端序号，通常取 <see cref="NextClientSeq"/>。</param>
    /// <param name="verb">命令动词 1–5。</param>
    /// <param name="slot">手牌槽位；非出牌/补杠动词为 0。</param>
    /// <param name="cardId">物理牌 id；无牌命令为 0。</param>
    /// <param name="cancellationToken">外部取消令牌。</param>
    /// <returns>写出完成的任务。</returns>
    public Task SendCommandAsync(
        long decisionId,
        long clientSeq,
        CommandVerb verb,
        ushort slot,
        ushort cardId,
        CancellationToken cancellationToken)
    {
        byte[] frame = new byte[FrameCodec.HeaderBytes + CommandPayloadBytes];
        int written = FrameCodec.WriteCommand(frame, new CommandMessage(decisionId, clientSeq, (byte)verb, slot, cardId));
        return SendFrameAsync(frame, written, cancellationToken);
    }

    /// <summary>发送大厅命令（verb 6/7）：decisionId 为 0，clientSeq 由本类取下一个；写失败静默。</summary>
    /// <param name="verb">大厅动词（<c>LobbyVerbs.Start</c>/<c>Ready</c>）。</param>
    /// <param name="cancellationToken">外部取消令牌。</param>
    /// <param name="slot">Ready 命令的目标标志（0 准备 / 1 取消准备）。</param>
    /// <returns>写出完成的任务。</returns>
    public Task SendLobbyCommandAsync(byte verb, CancellationToken cancellationToken, ushort slot = 0)
    {
        byte[] frame = new byte[FrameCodec.HeaderBytes + CommandPayloadBytes];
        int written = FrameCodec.WriteCommand(frame, new CommandMessage(0, NextClientSeq(), verb, slot, 0));
        return SendFrameAsync(frame, written, cancellationToken);
    }

    /// <summary>发送 Ack（<c>lastAppliedSeq i64</c>）；由 <see cref="NetworkSyncChannel"/> 整批校验应用后回调。</summary>
    /// <param name="ackSeq">最后应用的视角流序号。</param>
    /// <returns>写出完成的任务。</returns>
    public Task SendAck(long ackSeq)
    {
        byte[] frame = new byte[FrameCodec.HeaderBytes + sizeof(long)];
        int written = FrameCodec.WriteAck(frame, ackSeq);
        return SendFrameAsync(frame, written, _token);
    }

    /// <summary>发送心跳 Ping（无 payload）；写失败静默。</summary>
    /// <returns>写出完成的任务。</returns>
    public Task SendPingAsync()
    {
        byte[] frame = new byte[FrameCodec.HeaderBytes];
        int written = FrameCodec.WritePing(frame);
        return SendFrameAsync(frame, written, _token);
    }

    /// <summary>窥视队头同步批的 <c>SeqBase</c>（不弹出）；队列为空返回 false。</summary>
    public bool TryPeekBatchSeqBase(out long seqBase)
    {
        lock (_queueGate)
        {
            if (_batches.Count == 0)
            {
                seqBase = 0;
                return false;
            }

            seqBase = _batches.Peek().SeqBase;
            return true;
        }
    }

    /// <summary>取一批已解码的同构同步记录；主线程排空入口（首次调用即接管交接 ring）。</summary>
    /// <param name="batch">成功时为该批同步记录。</param>
    /// <returns>取到返回 true。</returns>
    public bool TryDequeueBatch(out ReceivedSyncBatch batch)
    {
        lock (_queueGate)
        {
            if (_batches.Count == 0)
            {
                batch = default;
                return false;
            }

            batch = _batches.Dequeue();
            Volatile.Write(ref _consumerStarted, 1);
            return true;
        }
    }

    /// <summary>取一帧 Sync 载荷；主线程排空入口（大厅态等幂等快照）。</summary>
    /// <param name="kind">kind 字节。</param>
    /// <param name="payload">kind 之后的载荷副本。</param>
    /// <returns>取到返回 true。</returns>
    public bool TryDequeueSync(out byte kind, out ReadOnlyMemory<byte> payload)
    {
        lock (_queueGate)
        {
            if (_syncs.Count == 0)
            {
                kind = 0;
                payload = default;
                return false;
            }

            SyncEnvelope envelope = _syncs.Dequeue();
            kind = envelope.Kind;
            payload = new ReadOnlyMemory<byte>(envelope.Payload);
            return true;
        }
    }

    /// <summary>关闭连接并通知 <see cref="Closed"/>；可重复调用，原因只记首次。</summary>
    /// <param name="reason">关闭原因，只用于日志与 <see cref="CloseReason"/>，不上线。</param>
    public void Close(string reason)
    {
        SignalClosed(reason);
        _connection.Close(reason);
    }

    /// <summary>取消读循环与心跳并释放连接；可重复调用。</summary>
    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        _cts.Cancel();
        _connection.Close(DisposedReason);

        Task? readTask = _readTask;
        Task? heartbeatTask = _heartbeatTask;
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

    /// <summary>后台读循环：SyncBatch 入队、Sync 分发、Ping 回 Pong、Pong 只刷新计时。</summary>
    private async Task ReadLoopAsync(CancellationToken cancellationToken)
    {
        byte[] buffer = new byte[FrameCodec.MaxFrameBytes + FrameCodec.LengthPrefixBytes];
        try
        {
            while (!cancellationToken.IsCancellationRequested)
            {
                FrameReadStatus status = await _connection.ReadFrameAsync(buffer, cancellationToken)
                    .ConfigureAwait(false);
                if (status == FrameReadStatus.Malformed)
                {
                    Fail(ProtocolErrorReason);
                    return;
                }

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
                    Fail(ProtocolErrorReason);
                    return;
                }

                Volatile.Write(ref _lastInboundTimestamp, _clock.GetTimestamp());

                switch (type)
                {
                    case FrameTypes.SyncBatch:
                        if (!HandleSyncBatch(payload))
                        {
                            return;
                        }

                        break;

                    case FrameTypes.Sync:
                        if (!HandleSync(payload))
                        {
                            return;
                        }

                        break;

                    case FrameTypes.Ping:
                        await SendPongAsync(cancellationToken).ConfigureAwait(false);
                        break;

                    case FrameTypes.Pong:
                        break;

                    case FrameTypes.Reject:
                        Fail(RejectedReason);
                        return;

                    default:
                        Fail(ProtocolErrorReason);
                        return;
                }
            }
        }
        catch (Exception exception) when (IsTransportFailure(exception))
        {
        }
        finally
        {
            SignalClosed(Volatile.Read(ref _closeReason) ?? "closed");
        }
    }

    /// <summary>SyncBatch：经 <see cref="SyncBatchCodec.TryReadPayload"/> 解码并还原为 <see cref="SyncRecord"/> 序列入队。</summary>
    private bool HandleSyncBatch(ReadOnlySpan<byte> payload)
    {
        if (!SyncBatchCodec.TryReadPayload(payload, out SyncBatchHeader header, out SyncBatchRecord[] wireRecords))
        {
            Fail(ProtocolErrorReason);
            return false;
        }

        SyncRecord[] records = new SyncRecord[wireRecords.Length];
        for (int index = 0; index < wireRecords.Length; index++)
        {
            long seq = header.SeqBase == 0 ? 0 : header.SeqBase + index;
            records[index] = BatchAssembler.FromWireRecord(in wireRecords[index], seq);
        }

        return EnqueueBatch(new ReceivedSyncBatch(header.Tick, header.SeqBase, records));
    }

    /// <summary>把一批放进待消费队列；溢出时保留最后一批、置 <see cref="NeedsResync"/> 并按失步关闭。</summary>
    private bool EnqueueBatch(in ReceivedSyncBatch batch)
    {
        bool overflow = false;
        lock (_queueGate)
        {
            int handoffCapacity = SelfSeat == SpectatorSeat || _isReconnect
                ? SpectatorHandoffBatchCapacity
                : HandoffBatchCapacity;
            int capacity = Volatile.Read(ref _consumerStarted) != 0 ? LiveBatchCapacity : handoffCapacity;
            if (_batches.Count >= capacity)
            {
                _batches.Clear();
                _batches.Enqueue(batch);
                Volatile.Write(ref _needsResync, 1);
                overflow = true;
            }
            else
            {
                _batches.Enqueue(batch);
            }
        }

        if (overflow)
        {
            Fail(DesyncReason);
        }

        return !overflow;
    }

    /// <summary>Sync：kind 之后载荷复制成自有副本；进待消费队列并触发 <see cref="SyncReceived"/>。</summary>
    private bool HandleSync(ReadOnlySpan<byte> payload)
    {
        if (payload.Length < SyncEncoder.KindBytes)
        {
            Fail(ProtocolErrorReason);
            return false;
        }

        byte kind = payload[0];
        byte[] owned = payload[1..].ToArray();
        lock (_queueGate)
        {
            if (_syncs.Count >= SyncQueueCapacity)
            {
                _syncs.Dequeue();
            }

            _syncs.Enqueue(new SyncEnvelope(kind, owned));
        }

        SyncReceived?.Invoke(kind, new ReadOnlyMemory<byte>(owned));
        return true;
    }

    /// <summary>客户端心跳：与宿主同一套 <see cref="HeartbeatMonitor"/> 计时（5s 发 Ping、15s 判死）。</summary>
    private async Task HeartbeatLoopAsync(CancellationToken cancellationToken)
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
                    Fail(HeartbeatTimeoutReason);
                    return;
                }

                if (action == HeartbeatAction.Ping)
                {
                    await SendPingAsync().ConfigureAwait(false);
                }
            }
        }
        catch (Exception exception) when (IsTransportFailure(exception))
        {
        }
    }

    private Task SendPongAsync(CancellationToken cancellationToken)
    {
        byte[] frame = new byte[FrameCodec.HeaderBytes];
        int written = SyncEncoder.WritePong(frame);
        return SendFrameAsync(frame, written, cancellationToken);
    }

    private async Task SendFrameAsync(byte[] frame, int length, CancellationToken cancellationToken)
    {
        bool acquired = false;
        try
        {
            await _sendGate.WaitAsync(cancellationToken).ConfigureAwait(false);
            acquired = true;
            if (_connection.IsOpen)
            {
                await _connection.SendAsync(frame.AsMemory(0, length), cancellationToken).ConfigureAwait(false);
            }
        }
        catch (Exception exception) when (IsTransportFailure(exception))
        {
        }
        finally
        {
            if (acquired)
            {
                try
                {
                    _sendGate.Release();
                }
                catch (ObjectDisposedException)
                {
                }
            }
        }
    }

    private void Fail(string reason)
    {
        SignalClosed(reason);
        _connection.Close(reason);
    }

    private void SignalClosed(string reason)
    {
        Interlocked.CompareExchange(ref _closeReason, reason, null);
        if (Interlocked.Exchange(ref _closedSignaled, 1) != 0)
        {
            return;
        }

        Closed?.Invoke(Volatile.Read(ref _closeReason) ?? reason);
    }

    private static bool IsTransportFailure(Exception exception) =>
        exception is IOException or SocketException or ObjectDisposedException or OperationCanceledException;

    private readonly record struct SyncEnvelope(byte Kind, byte[] Payload);
}
