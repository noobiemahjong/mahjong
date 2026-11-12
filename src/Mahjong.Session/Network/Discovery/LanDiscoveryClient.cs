using System.Buffers.Binary;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Security.Cryptography;
using Mahjong.Core.Content;

namespace Mahjong.Session.Network.Discovery;

/// <summary>
/// 局域网发现客户端：一轮内向各网段广播请求，在 1 秒窗口内收集应答并按房间身份聚合。
/// 同一 16 字节 roomId 的多个来源端点合并成一个候选，端点去重后按地址与端口升序、主端点取排序首个；
/// 不同 roomId 各成一个候选；整轮结果按主端点升序排序后整体替换快照，跨轮不留残留。
/// 单飞与 500ms 限速都由本类施加；限速与行时间戳经 <see cref="DiscoveryOptions.TimeProvider"/>，
/// 一轮的 1 秒收集窗口是真实计时器（内部 <c>CancellationTokenSource.CancelAfter</c>），不经 TimeProvider。
/// </summary>
public sealed class LanDiscoveryClient : IDisposable
{
    private const int MaxFramesPerRound = 64;
    private static readonly TimeSpan MinimumRoundInterval = TimeSpan.FromMilliseconds(500);
    private static readonly TimeSpan CollectionWindow = TimeSpan.FromSeconds(1);

    private readonly DiscoveryOptions _options;
    private readonly IDiscoveryTransport _transport;

    private ReadOnlyMemory<byte>? _localContentHash;
    private IReadOnlyList<RoomCandidate> _lastSnapshot = Array.Empty<RoomCandidate>();
    private long _lastRoundStartTimestamp;
    private bool _hasRoundStarted;
    private int _refreshing;
    private int _disposed;

    /// <summary>创建客户端。</summary>
    /// <param name="options">发现端口、回环探测与时间源；省略时使用默认值。</param>
    /// <param name="transport">收发实现；省略时使用 <see cref="UdpDiscoveryTransport"/>，测试可注入内存实现。</param>
    /// <param name="localContentHash">本地内容哈希（32 字节）；省略时在首次 <see cref="RefreshAsync"/> 懒加载 <see cref="ContentCatalog"/>，加载失败抛给调用方。</param>
    /// <exception cref="ArgumentException"><paramref name="localContentHash"/> 非 null 但不是 32 字节。</exception>
    public LanDiscoveryClient(
        DiscoveryOptions? options = null,
        IDiscoveryTransport? transport = null,
        ReadOnlyMemory<byte>? localContentHash = null)
    {
        _options = options ?? new DiscoveryOptions();
        _transport = transport ?? new UdpDiscoveryTransport();

        if (localContentHash is { } hash)
        {
            if (hash.Length != DiscoveryMessage.ContentHashLength)
            {
                throw new ArgumentException(
                    $"localContentHash must be {DiscoveryMessage.ContentHashLength} bytes.",
                    nameof(localContentHash));
            }

            _localContentHash = hash.ToArray();
        }
    }

    /// <summary>上一轮成功完成的快照；只读，调用方不能修改内部列表。</summary>
    public IReadOnlyList<RoomCandidate> LastSnapshot => _lastSnapshot;

    /// <summary>
    /// 执行一轮发现。正在刷新或距上一轮起点不足 500ms 时直接返回 <see cref="LastSnapshot"/>；
    /// 内部 1 秒窗口到点返回已收结果（可能为空），外部取消原样抛 <see cref="OperationCanceledException"/>。
    /// </summary>
    /// <param name="cancellationToken">外部取消令牌。</param>
    /// <returns>一行/房：每个房间一个候选，按主端点 <see cref="RoomCandidate.EndPoint"/> 升序排序；无应答时为空列表。</returns>
    /// <exception cref="ObjectDisposedException">客户端已释放。</exception>
    /// <exception cref="OperationCanceledException"><paramref name="cancellationToken"/> 已取消。</exception>
    /// <exception cref="Mahjong.Core.Content.ContentLoadException">首次懒加载内容哈希失败。</exception>
    public async Task<IReadOnlyList<RoomCandidate>> RefreshAsync(CancellationToken cancellationToken)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        cancellationToken.ThrowIfCancellationRequested();

        if (Interlocked.CompareExchange(ref _refreshing, 1, 0) != 0)
        {
            return LastSnapshot;
        }

        try
        {
            TimeProvider timeProvider = _options.TimeProvider;
            if (_hasRoundStarted
                && timeProvider.GetElapsedTime(_lastRoundStartTimestamp) < MinimumRoundInterval)
            {
                return LastSnapshot;
            }

            ReadOnlyMemory<byte> expectedContentHash = ResolveLocalContentHash();
            IReadOnlyList<IPAddress> targets = BroadcastAddresses.ResolveTargets(_options.ProbeLoopback);
            uint nonce = CreateNonce();
            byte[] request = DiscoveryMessage.EncodeRequest(nonce);

            _lastRoundStartTimestamp = timeProvider.GetTimestamp();
            _hasRoundStarted = true;

            // 键按 roomId 的 16 字节内容比较；同一房间的多帧只累计端点，其余字段以首帧为准。
            Dictionary<RoomIdKey, RoomEntry> rooms = [];
            int frameCount = 0;

            using CancellationTokenSource window = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            window.CancelAfter(CollectionWindow);

            try
            {
                foreach (IPAddress address in targets)
                {
                    IPEndPoint target = new(address, _options.DiscoveryPort);
                    try
                    {
                        await _transport
                            .SendAsync(request, target, !IPAddress.IsLoopback(address), window.Token)
                            .ConfigureAwait(false);
                    }
                    catch (SocketException)
                    {
                    }
                    catch (NetworkInformationException)
                    {
                    }
                }

                while (frameCount < MaxFramesPerRound)
                {
                    DiscoveryDatagram? datagram;
                    try
                    {
                        datagram = await _transport.ReceiveAsync(window.Token).ConfigureAwait(false);
                    }
                    catch (SocketException)
                    {
                        break;
                    }

                    if (datagram is null)
                    {
                        break;
                    }

                    frameCount++;
                    DiscoveryDatagram received = datagram.Value;
                    if (received.Payload.Length > DiscoveryLimits.MaxDatagramBytes)
                    {
                        continue;
                    }

                    if (!DiscoveryMessage.TryParseResponse(
                            received.Payload.Span,
                            received.From,
                            timeProvider.GetTimestamp(),
                            expectedContentHash.Span,
                            out uint echoedNonce,
                            out RoomCandidate? candidate))
                    {
                        continue;
                    }

                    if (echoedNonce != nonce || candidate is null)
                    {
                        continue;
                    }

                    if (!RoomIdKey.TryCreate(candidate.RoomId.Span, out RoomIdKey roomKey))
                    {
                        continue;
                    }

                    if (!rooms.TryGetValue(roomKey, out RoomEntry? entry))
                    {
                        rooms[roomKey] = new RoomEntry(echoedNonce, candidate, received.From);
                        continue;
                    }

                    if (entry.Nonce == echoedNonce && entry.ContainsEndPoint(received.From))
                    {
                        continue;
                    }

                    entry.AddEndPoint(received.From);
                }
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
            }

            RoomCandidate[] ordered = rooms.Values
                .Select(entry => entry.ToCandidate())
                .OrderBy(candidate => candidate.EndPoint, EndPointComparer.Instance)
                .ToArray();
            _lastSnapshot = Array.AsReadOnly(ordered);
            return _lastSnapshot;
        }
        finally
        {
            Volatile.Write(ref _refreshing, 0);
        }
    }

    /// <summary>释放客户端与注入的传输；可重复调用。</summary>
    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        _transport.Dispose();
    }

    private ReadOnlyMemory<byte> ResolveLocalContentHash()
    {
        if (_localContentHash is { } supplied)
        {
            return supplied;
        }

        ReadOnlyMemory<byte> loaded = ContentCatalog.Load(ContentPaths.Resolve()).ContentHash;
        _localContentHash = loaded;
        return loaded;
    }

    private static uint CreateNonce()
    {
        byte[] bytes = RandomNumberGenerator.GetBytes(4);
        return BinaryPrimitives.ReadUInt32LittleEndian(bytes);
    }

    /// <summary>一轮内一个房间的累计状态：首帧字段、首帧 nonce 与全部来源端点。</summary>
    private sealed class RoomEntry
    {
        private readonly HashSet<IPEndPoint> _endPoints = [];

        internal RoomEntry(uint nonce, RoomCandidate candidate, IPEndPoint endPoint)
        {
            Nonce = nonce;
            Candidate = candidate;
            _endPoints.Add(endPoint);
        }

        internal uint Nonce { get; }

        internal RoomCandidate Candidate { get; }

        internal bool ContainsEndPoint(IPEndPoint endPoint) => _endPoints.Contains(endPoint);

        internal void AddEndPoint(IPEndPoint endPoint) => _endPoints.Add(endPoint);

        /// <summary>合成为候选：端点按 <see cref="EndPointComparer"/> 升序，主端点取首个，其余字段保持首帧。</summary>
        internal RoomCandidate ToCandidate()
        {
            IPEndPoint[] ordered = _endPoints
                .OrderBy(endPoint => endPoint, EndPointComparer.Instance)
                .ToArray();
            return Candidate with { EndPoint = ordered[0], EndPoints = ordered };
        }
    }

    /// <summary>
    /// 房间身份键：按 roomId 的 16 字节内容做相等与哈希。
    /// <see cref="ReadOnlyMemory{T}"/> 的相等是按引用比较，不能直接作字典键，因此拆成两个 64 位整数保存。
    /// </summary>
    private readonly struct RoomIdKey : IEquatable<RoomIdKey>
    {
        private readonly ulong _low;
        private readonly ulong _high;

        private RoomIdKey(ulong low, ulong high)
        {
            _low = low;
            _high = high;
        }

        /// <summary>
        /// 按 16 字节内容创建键。长度不符时返回 false：解析路径保证 roomId 恰 16 字节，长度漂移说明报文实现与解析不一致，调用方丢弃该帧。
        /// </summary>
        internal static bool TryCreate(ReadOnlySpan<byte> roomId, out RoomIdKey key)
        {
            if (roomId.Length != DiscoveryMessage.RoomIdLength)
            {
                key = default;
                return false;
            }

            key = new RoomIdKey(
                BinaryPrimitives.ReadUInt64LittleEndian(roomId),
                BinaryPrimitives.ReadUInt64LittleEndian(roomId[sizeof(ulong)..]));
            return true;
        }

        public bool Equals(RoomIdKey other) => _low == other._low && _high == other._high;

        public override bool Equals(object? obj) => obj is RoomIdKey other && Equals(other);

        public override int GetHashCode() => HashCode.Combine(_low, _high);
    }

    private sealed class EndPointComparer : IComparer<IPEndPoint>
    {
        internal static readonly EndPointComparer Instance = new();

        public int Compare(IPEndPoint? left, IPEndPoint? right)
        {
            if (ReferenceEquals(left, right))
            {
                return 0;
            }

            if (left is null)
            {
                return -1;
            }

            if (right is null)
            {
                return 1;
            }

            int addressOrder = left.Address.GetAddressBytes().AsSpan()
                .SequenceCompareTo(right.Address.GetAddressBytes());
            return addressOrder != 0 ? addressOrder : left.Port.CompareTo(right.Port);
        }
    }
}
