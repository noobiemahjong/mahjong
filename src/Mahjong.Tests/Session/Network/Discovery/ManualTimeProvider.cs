using System.Net;
using Mahjong.Session.Network.Discovery;

namespace Mahjong.Tests.Session.Network.Discovery;

/// <summary>
/// 测试支撑：可手动推进的 <see cref="TimeProvider"/>。时间戳单位取 <see cref="TimeSpan.Ticks"/>（1 单位 = 100ns），
/// 因此 <see cref="Advance"/> 能精确落在 500ms 限速边界两侧。
/// </summary>
internal sealed class ManualTimeProvider : TimeProvider
{
    private long _timestamp;
    private DateTimeOffset _utcNow;

    /// <summary>从 2026-01-01T00:00:00Z 起步，时间戳为 0。</summary>
    internal ManualTimeProvider()
        : this(new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero))
    {
    }

    /// <summary>从给定 UTC 时间起步，时间戳为 0。</summary>
    /// <param name="utcNow">初始 UTC 时间。</param>
    internal ManualTimeProvider(DateTimeOffset utcNow) => _utcNow = utcNow;

    /// <summary>时间戳频率：每秒 1e7 个 tick。</summary>
    public override long TimestampFrequency => TimeSpan.TicksPerSecond;

    /// <summary>当前时间戳（自构造起累计的 tick 数），不读墙钟。</summary>
    /// <returns>累计 tick 数。</returns>
    public override long GetTimestamp() => _timestamp;

    /// <summary>手动维护的 UTC 时间。</summary>
    /// <returns>当前 UTC 时间。</returns>
    public override DateTimeOffset GetUtcNow() => _utcNow;

    /// <summary>把时间戳与 UTC 时间同时前进。</summary>
    /// <param name="delta">前进量。</param>
    internal void Advance(TimeSpan delta)
    {
        _timestamp += delta.Ticks;
        _utcNow += delta;
    }
}

/// <summary>
/// 测试用房间公布面：字段可改，默认值能通过写侧校验；<see cref="ContentHash"/> 默认 32 字节。
/// 一次应答内字段读取多次，用例在编码前固定字段即可。
/// </summary>
internal sealed class TestAdvertisement : IRoomAdvertisement
{
    /// <summary>本地内容哈希的固定值（32 字节），供需要「本地哈希」的用例复用。</summary>
    internal static readonly byte[] LocalHash = CreateHash(0x11);

    /// <summary>房间身份的 16 字节原始值；默认全 0x5A，需要区分房间时用 <see cref="CreateRoomId"/>。</summary>
    public ReadOnlyMemory<byte> RoomId { get; set; } = CreateRoomId(0x5A);

    /// <summary>房间码；默认空串表示单房。</summary>
    public string RoomCode { get; set; } = "";

    /// <summary>房间名。</summary>
    public string RoomName { get; set; } = "Test Room";

    /// <summary>房主名。</summary>
    public string HostName { get; set; } = "Test Host";

    /// <summary>已加入玩家数。</summary>
    public byte Players { get; set; }

    /// <summary>座位数上限。</summary>
    public byte MaxPlayers { get; set; } = 4;

    /// <summary>对局 TCP 端口。</summary>
    public ushort GamePort { get; set; } = 41000;

    /// <summary>协议版本，默认取本地常量。</summary>
    public ushort ProtocolVersion { get; set; } = Mahjong.Core.Protocol.ProtocolVersion.Value;

    /// <summary>规则版本，默认取本地常量。</summary>
    public ushort RulesVersion { get; set; } = Mahjong.Core.Protocol.RulesVersion.Value;

    /// <summary>内容哈希，默认 <see cref="CreateHash"/> 的 32 字节。</summary>
    public ReadOnlyMemory<byte> ContentHash { get; set; } = CreateHash(0x11);

    /// <summary>逻辑 tick 率。</summary>
    public byte TickRate { get; set; } = 30;

    /// <summary>是否设了密码。</summary>
    public bool HasPassword { get; set; }

    /// <summary>是否在对局中。</summary>
    public bool IsPlaying { get; set; }

    /// <summary>生成 32 字节哈希：第 i 字节 = <paramref name="seed"/> + i。</summary>
    /// <param name="seed">起始字节。</param>
    /// <returns>32 字节哈希。</returns>
    internal static byte[] CreateHash(byte seed)
    {
        byte[] hash = new byte[DiscoveryMessage.ContentHashLength];
        for (int index = 0; index < hash.Length; index++)
        {
            hash[index] = (byte)(seed + index);
        }

        return hash;
    }

    /// <summary>生成 16 字节房间身份：每个字节都等于 <paramref name="seed"/>，不同种子的值互不相等。</summary>
    /// <param name="seed">填充字节。</param>
    /// <returns>16 字节 roomId 数组。</returns>
    internal static byte[] CreateRoomId(byte seed)
    {
        byte[] roomId = new byte[DiscoveryMessage.RoomIdLength];
        Array.Fill(roomId, seed);
        return roomId;
    }
}

/// <summary>
/// 测试用传输：发送时解析 9 字节请求并记住本轮 nonce，接收按预置脚本回帧；
/// 脚本用尽后返回 <c>null</c>，让收集窗口立即结束。
/// </summary>
internal sealed class FakeDiscoveryTransport : IDiscoveryTransport
{
    private readonly Queue<Func<uint, DiscoveryDatagram?>> _script = new();
    private readonly List<byte[]> _sentPayloads = [];
    private readonly List<IPEndPoint> _sentTargets = [];
    private readonly TaskCompletionSource _firstSend = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private uint _lastNonce;

    /// <summary>已发送的请求帧数。</summary>
    internal int SendCount => _sentPayloads.Count;

    /// <summary>最近一次发送的请求里的 nonce（由 9 字节请求解析得到）。</summary>
    internal uint LastNonce => _lastNonce;

    /// <summary>已发送的请求字节，按发送顺序。</summary>
    internal IReadOnlyList<byte[]> SentPayloads => _sentPayloads;

    /// <summary>已发送的目标端点，按发送顺序。</summary>
    internal IReadOnlyList<IPEndPoint> SentTargets => _sentTargets;

    /// <summary>第一次发送完成的信号，供单飞用例等待请求已发出。</summary>
    internal Task FirstSend => _firstSend.Task;

    /// <summary>排入一帧应答：nonce 用本轮请求里的值回显。</summary>
    /// <param name="advertisement">应答里的房间公布面。</param>
    /// <param name="from">数据报来源端点。</param>
    internal void EnqueueResponse(IRoomAdvertisement advertisement, IPEndPoint from) =>
        _script.Enqueue(nonce => new DiscoveryDatagram(from, DiscoveryMessage.EncodeResponse(nonce, advertisement)));

    /// <summary>排入一帧用指定 nonce 编码的应答，用于验证非本轮 nonce 被丢弃。</summary>
    /// <param name="foreignNonce">写进应答的 nonce。</param>
    /// <param name="advertisement">应答里的房间公布面。</param>
    /// <param name="from">数据报来源端点。</param>
    internal void EnqueueResponseWithNonce(uint foreignNonce, IRoomAdvertisement advertisement, IPEndPoint from) =>
        _script.Enqueue(_ => new DiscoveryDatagram(from, DiscoveryMessage.EncodeResponse(foreignNonce, advertisement)));

    /// <summary>排入一帧原始字节，用于验证坏帧不建行。</summary>
    /// <param name="payload">数据报字节。</param>
    /// <param name="from">数据报来源端点。</param>
    internal void EnqueueRaw(ReadOnlyMemory<byte> payload, IPEndPoint from) =>
        _script.Enqueue(_ => new DiscoveryDatagram(from, payload));

    /// <summary>排入「窗口结束」：接收返回 <c>null</c>。</summary>
    internal void EnqueueNothing() => _script.Enqueue(_ => null);

    /// <summary>发送一帧请求，解析并记住 nonce。</summary>
    /// <param name="payload">请求字节。</param>
    /// <param name="target">目标端点。</param>
    /// <param name="broadcast">是否广播目标。</param>
    /// <param name="ct">取消令牌。</param>
    /// <returns>已完成的任务。</returns>
    public ValueTask SendAsync(ReadOnlyMemory<byte> payload, IPEndPoint target, bool broadcast, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        _ = broadcast;

        byte[] copy = payload.ToArray();
        if (!DiscoveryMessage.TryParseRequest(copy, out _lastNonce))
        {
            throw new InvalidOperationException("测试传输只接受 9 字节发现请求。");
        }

        _sentPayloads.Add(copy);
        _sentTargets.Add(target);
        _firstSend.TrySetResult();
        return ValueTask.CompletedTask;
    }

    /// <summary>取下一帧脚本；脚本为空时返回 <c>null</c>。</summary>
    /// <param name="ct">取消令牌。</param>
    /// <returns>一帧数据报或 <c>null</c>。</returns>
    public ValueTask<DiscoveryDatagram?> ReceiveAsync(CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (_script.Count == 0)
        {
            return ValueTask.FromResult<DiscoveryDatagram?>(null);
        }

        Func<uint, DiscoveryDatagram?> step = _script.Dequeue();
        return ValueTask.FromResult(step(_lastNonce));
    }

    /// <summary>释放传输；本实现不持有资源。</summary>
    public void Dispose()
    {
    }
}

/// <summary>
/// 测试用传输：发送只计数，接收一直等外部取消（内部 1 秒窗口到点时取消）。
/// 用于验证窗口到点返回空列表与单飞重入；不用 sleep，只等取消信号。
/// </summary>
internal sealed class SilentDiscoveryTransport : IDiscoveryTransport
{
    private readonly TaskCompletionSource _firstSend = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private int _sendCount;

    /// <summary>已发送的请求帧数。</summary>
    internal int SendCount => Volatile.Read(ref _sendCount);

    /// <summary>第一次发送完成的信号。</summary>
    internal Task FirstSend => _firstSend.Task;

    /// <summary>发送一帧请求，只计数。</summary>
    /// <param name="payload">请求字节。</param>
    /// <param name="target">目标端点。</param>
    /// <param name="broadcast">是否广播目标。</param>
    /// <param name="ct">取消令牌。</param>
    /// <returns>已完成的任务。</returns>
    public ValueTask SendAsync(ReadOnlyMemory<byte> payload, IPEndPoint target, bool broadcast, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        _ = payload;
        _ = target;
        _ = broadcast;
        Interlocked.Increment(ref _sendCount);
        _firstSend.TrySetResult();
        return ValueTask.CompletedTask;
    }

    /// <summary>一直等到取消令牌触发，模拟永远没有应答的接收端。</summary>
    /// <param name="ct">取消令牌；窗口到点或外部取消时触发。</param>
    /// <returns>不会正常返回；取消时抛 <see cref="OperationCanceledException"/>。</returns>
    public async ValueTask<DiscoveryDatagram?> ReceiveAsync(CancellationToken ct)
    {
        await Task.Delay(Timeout.Infinite, ct);
        return null;
    }

    /// <summary>释放传输；本实现不持有资源。</summary>
    public void Dispose()
    {
    }
}

/// <summary>测试夹具：构造带显式 32B 本地哈希的客户端，避免触发 content/ 懒加载。</summary>
internal static class DiscoveryTestFixtures
{
    /// <summary>内存传输用例的固定发现端口；真实 socket 用例一律用动态端口。</summary>
    internal const int InMemoryDiscoveryPort = 40000;

    /// <summary>构造内存传输客户端：显式注入 32B 本地内容哈希，不走 content/ 目录的懒加载。</summary>
    /// <param name="transport">注入的传输。</param>
    /// <param name="timeProvider">注入的时间源。</param>
    /// <returns>客户端；调用方负责释放。</returns>
    internal static LanDiscoveryClient CreateClient(IDiscoveryTransport transport, TimeProvider timeProvider) =>
        new(
            new DiscoveryOptions { DiscoveryPort = InMemoryDiscoveryPort, TimeProvider = timeProvider },
            transport,
            new ReadOnlyMemory<byte>(TestAdvertisement.LocalHash));

    /// <summary>构造真实 UDP 客户端：只探测回环，显式注入 32B 本地内容哈希。</summary>
    /// <param name="discoveryPort">responder 监听的发现端口。</param>
    /// <returns>客户端；调用方负责释放。</returns>
    internal static LanDiscoveryClient CreateLoopbackClient(int discoveryPort) =>
        new(
            new DiscoveryOptions
            {
                DiscoveryPort = discoveryPort,
                ProbeLoopback = true,
                TimeProvider = new ManualTimeProvider(),
            },
            transport: null,
            localContentHash: new ReadOnlyMemory<byte>(TestAdvertisement.LocalHash));
}
