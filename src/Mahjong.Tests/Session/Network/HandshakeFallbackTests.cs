using System.Net;
using System.Net.Sockets;
using Mahjong.Core.Protocol;
using Mahjong.Session.Network;
using Mahjong.Session.Network.Discovery;
using Mahjong.Tests.Content.Tables;
using Mahjong.Tests.Session.Network.Discovery;
using Mahjong.Tests.Session.Support;
using Xunit;

namespace Mahjong.Tests.Session.Network;

/// <summary>
/// 加入回退路径（A4/C4）：<c>EndPoints</c> 逐端点尝试、首个 Welcome 即定、单端点 2s 与总 5s 预算、
/// <c>Compatible = false</c> 不发起、空 <c>EndPoints</c> 回退 <see cref="RoomCandidate.EndPoint"/>。
/// 尝试目标是「端点 IP + 候选 <c>GamePort</c>」（发现端点在 UDP 47777，不是加入端口），换算后去重。
/// 传输与时间源都是注入替身，无真实 socket、无 sleep。
/// </summary>
[Collection("network-loopback")]
public sealed class HandshakeFallbackTests
{
    [Fact]
    public async Task Join_TriesEndpointsInOrderAndStopsAtFirstWelcome()
    {
        FakeJoinTransport transport = new();

        // 端口换算后统一为候选 GamePort，因此用两个地址而不是两个端口保持「两个不同目标」。
        IPEndPoint first = new(IPAddress.Loopback, 41001);
        IPEndPoint second = new(IPAddress.Parse("127.0.0.2"), 41001);
        transport.Fail(first, new SocketException((int)SocketError.ConnectionRefused));
        transport.Succeed(second, WelcomeFrame(selfSeat: 0, roomCode: "R1"));
        RoomJoinClient client = new(transport, new ManualTimeProvider(), SessionTestSupport.Content.ContentHash);

        RoomJoinResult result = await client.JoinAsync(
            CreateCandidate(roomCode: "R1", endPoint: first, endPoints: [first, second]),
            new RoomJoinRequest(Name: "Tester", Password: "pw"),
            CancellationToken.None);

        Assert.Equal(RoomJoinStatus.Joined, result.Status);
        Assert.Equal(2, result.Attempts);
        Assert.Equal(new[] { first, second }, transport.AttemptedEndPoints);
        Assert.Equal(new[] { RoomJoinClient.EndpointTimeout, RoomJoinClient.EndpointTimeout }, transport.AttemptTimeouts);

        // Hello 只在成功的连接上发一次，且 RoomCode 由候选回填、token 首次全 0。
        byte[] helloFrame = Assert.Single(transport.SentFrames);
        Assert.True(FrameCodec.TryReadFrame(helloFrame, out byte type, out ReadOnlySpan<byte> payload));
        Assert.Equal(FrameTypes.Hello, type);
        Assert.True(HandshakeCodec.TryReadHello(payload, out HelloMessage hello));
        Assert.Equal("R1", hello.RoomCode);
        Assert.Equal("pw", hello.Password);
        Assert.Equal("Tester", hello.Name);
        Assert.Equal(HandshakeRoles.Player, hello.Role);
        Assert.Equal(new byte[HandshakeCodec.PlayerTokenBytes], hello.PlayerToken);
    }

    [Fact]
    public async Task Join_SkipsIncompatibleCandidateAndFallsBackToEndPoint()
    {
        IPEndPoint only = new(IPAddress.Loopback, 41003);
        FakeJoinTransport idle = new();
        RoomJoinClient client = new(idle, new ManualTimeProvider(), SessionTestSupport.Content.ContentHash);

        RoomJoinResult incompatible = await client.JoinAsync(
            CreateCandidate(roomCode: "R1", endPoint: only, endPoints: [only]) with { Compatible = false },
            new RoomJoinRequest(),
            CancellationToken.None);
        Assert.Equal(RoomJoinStatus.Failed, incompatible.Status);
        Assert.Equal("incompatible", incompatible.FailureReason);
        Assert.Equal(0, incompatible.Attempts);
        Assert.Empty(idle.AttemptedEndPoints);

        FakeJoinTransport fallback = new();
        fallback.Succeed(only, WelcomeFrame(selfSeat: 2));
        RoomJoinClient fallbackClient = new(fallback, new ManualTimeProvider(), SessionTestSupport.Content.ContentHash);
        RoomJoinResult joined = await fallbackClient.JoinAsync(
            CreateCandidate(roomCode: "R1", endPoint: only, endPoints: []) with { EndPoints = [] },
            new RoomJoinRequest(),
            CancellationToken.None);

        Assert.Equal(RoomJoinStatus.Joined, joined.Status);
        Assert.Equal(1, joined.Attempts);
        Assert.Equal(new[] { only }, fallback.AttemptedEndPoints);
        Assert.Equal((byte)2, joined.Welcome!.Value.SelfSeat);
    }

    [Fact]
    public async Task Join_UsesTwoSecondsPerEndpointAndFiveSecondsTotalBudget()
    {
        FakeJoinTransport transport = new();
        // 端口换算后统一为候选 GamePort，因此用四个地址保持「四个不同目标」。
        IPEndPoint[] endpoints =
        [
            new(IPAddress.Loopback, 41004),
            new(IPAddress.Parse("127.0.0.2"), 41004),
            new(IPAddress.Parse("127.0.0.3"), 41004),
            new(IPAddress.Parse("127.0.0.4"), 41004),
        ];
        foreach (IPEndPoint endPoint in endpoints)
        {
            transport.Fail(endPoint, new TimeoutException($"连接 {endPoint} 超时。"));
        }

        RoomJoinClient client = new(transport, new ManualTimeProvider(), SessionTestSupport.Content.ContentHash);
        RoomJoinResult result = await client.JoinAsync(
            CreateCandidate(roomCode: "", endPoint: endpoints[0], endPoints: endpoints),
            new RoomJoinRequest(),
            CancellationToken.None);

        Assert.Equal(RoomJoinStatus.Failed, result.Status);
        Assert.Equal(3, result.Attempts);
        Assert.Equal(3, transport.AttemptedEndPoints.Count);
        Assert.Empty(transport.SentFrames);
        Assert.Equal(
            new[] { TimeSpan.FromSeconds(2), TimeSpan.FromSeconds(2), TimeSpan.FromSeconds(1) },
            transport.AttemptTimeouts);
    }

    [Fact]
    public async Task Join_DiscoveryCandidate_UsesGamePortForEveryEndPointInOrder()
    {
        const ushort gamePort = 5001;
        IPEndPoint firstSource = new(IPAddress.Loopback, DiscoverySourcePort);
        IPEndPoint secondSource = new(IPAddress.Parse("127.0.0.2"), DiscoverySourcePort);
        IPEndPoint[] sources = [firstSource, secondSource, firstSource];
        FakeJoinTransport transport = new();
        RoomJoinClient client = new(transport, new ManualTimeProvider(), SessionTestSupport.Content.ContentHash);

        RoomJoinResult result = await client.JoinAsync(
            CreateCandidate(roomCode: "R1", endPoint: firstSource, endPoints: sources) with { GamePort = gamePort },
            new RoomJoinRequest(),
            CancellationToken.None);

        Assert.Equal(RoomJoinStatus.Failed, result.Status);
        Assert.Equal(2, result.Attempts);
        Assert.Equal(
            new[] { new IPEndPoint(firstSource.Address, gamePort), new IPEndPoint(secondSource.Address, gamePort) },
            transport.AttemptedEndPoints);
    }

    [Fact]
    public async Task Join_ZeroGamePort_FallsBackToEndPointPort()
    {
        IPEndPoint source = new(IPAddress.Loopback, DiscoverySourcePort);
        FakeJoinTransport transport = new();
        transport.Succeed(source, WelcomeFrame(selfSeat: 1, roomCode: "R1"));
        RoomJoinClient client = new(transport, new ManualTimeProvider(), SessionTestSupport.Content.ContentHash);

        RoomJoinResult result = await client.JoinAsync(
            CreateCandidate(roomCode: "R1", endPoint: source, endPoints: [source]) with { GamePort = 0 },
            new RoomJoinRequest(),
            CancellationToken.None);

        Assert.Equal(RoomJoinStatus.Joined, result.Status);
        Assert.Equal(new[] { source }, transport.AttemptedEndPoints);
    }

    [Fact]
    public async Task Join_EmptyEndPoints_UsesEndPointIpWithGamePort()
    {
        const ushort gamePort = 5001;
        IPEndPoint source = new(IPAddress.Parse("127.0.0.3"), DiscoverySourcePort);
        IPEndPoint expected = new(source.Address, gamePort);
        FakeJoinTransport transport = new();
        transport.Succeed(expected, WelcomeFrame(selfSeat: 3, roomCode: "R1"));
        RoomJoinClient client = new(transport, new ManualTimeProvider(), SessionTestSupport.Content.ContentHash);

        RoomJoinResult result = await client.JoinAsync(
            CreateCandidate(roomCode: "R1", endPoint: source, endPoints: []) with { EndPoints = [], GamePort = gamePort },
            new RoomJoinRequest(),
            CancellationToken.None);

        Assert.Equal(RoomJoinStatus.Joined, result.Status);
        Assert.Equal(new[] { expected }, transport.AttemptedEndPoints);
    }

    [Fact]
    public async Task Join_ManualCandidate_KeepsEndPointPort()
    {
        IPEndPoint manual = new(IPAddress.Loopback, 5001);
        FakeJoinTransport transport = new();
        transport.Succeed(manual, WelcomeFrame(selfSeat: 0, roomCode: "R1"));
        RoomJoinClient client = new(transport, new ManualTimeProvider(), SessionTestSupport.Content.ContentHash);

        RoomJoinResult result = await client.JoinAsync(
            RoomCandidate.CreateLocal(
                manual,
                "R1",
                SessionTestSupport.Content.ContentHash,
                ProtocolVersion.Value,
                RulesVersion.Value,
                10),
            new RoomJoinRequest(),
            CancellationToken.None);

        Assert.Equal(RoomJoinStatus.Joined, result.Status);
        Assert.Equal(new[] { manual }, transport.AttemptedEndPoints);
    }

    /// <summary>发现应答的来源端口：UDP 47777，不是对局 TCP 端口。</summary>
    private const int DiscoverySourcePort = 47777;

    private static RoomCandidate CreateCandidate(string roomCode, IPEndPoint endPoint, IReadOnlyList<IPEndPoint> endPoints) =>
        new(
            endPoint,
            roomCode,
            "Test Room",
            "Test Host",
            0,
            4,
            (ushort)endPoint.Port,
            ProtocolVersion.Value,
            RulesVersion.Value,
            SessionTestSupport.Content.ContentHash,
            10,
            false,
            false,
            true,
            string.Empty,
            0)
        {
            EndPoints = endPoints,
            RoomId = new byte[16],
        };

    private static byte[] WelcomeFrame(byte selfSeat, string roomCode = "")
    {
        WelcomeSetting[] settings =
        [
            new(HandshakeSettingsKeys.Rules, RulesVersion.Value.ToString()),
            new(HandshakeSettingsKeys.TurnTimeoutTicks, "600"),
            new(HandshakeSettingsKeys.ResponseTimeoutTicks, "150"),
            new(HandshakeSettingsKeys.SpectatorLimit, "8"),
            new(HandshakeSettingsKeys.OmniscientSpectator, "0"),
            new(HandshakeSettingsKeys.RoomCode, roomCode),
        ];
        WelcomeMessage welcome = new(selfSeat, new byte[HandshakeCodec.PlayerTokenBytes], roomCode, 10, settings);
        byte[] frame = new byte[HandshakeSettings.WelcomeFrameBytes(roomCode, settings)];
        int written = HandshakeCodec.WriteWelcome(frame, welcome);
        return written == frame.Length ? frame : frame[..written];
    }
}

/// <summary>注入传输：按端点预置成功应答或连接失败，并记录尝试顺序与每次预算。</summary>
internal sealed class FakeJoinTransport : ITransport
{
    private readonly Dictionary<IPEndPoint, Exception> _failures = [];
    private readonly Dictionary<IPEndPoint, byte[][]> _replies = [];

    internal List<IPEndPoint> AttemptedEndPoints { get; } = [];

    internal List<TimeSpan> AttemptTimeouts { get; } = [];

    internal List<byte[]> SentFrames { get; } = [];

    public EndPoint LocalEndPoint => new IPEndPoint(IPAddress.Loopback, 0);

    internal void Fail(IPEndPoint endPoint, Exception failure) => _failures[endPoint] = failure;

    internal void Succeed(IPEndPoint endPoint, params byte[][] frames) => _replies[endPoint] = frames;

    internal void RecordSentFrame(byte[] frame) => SentFrames.Add(frame);

    public void Bind(IPEndPoint endPoint) => throw new NotSupportedException("测试传输不监听。");

    public ValueTask<IConnection> AcceptAsync(CancellationToken cancellationToken) =>
        throw new NotSupportedException("测试传输不监听。");

    public ValueTask<IConnection> ConnectAsync(IPEndPoint endPoint, TimeSpan timeout, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        AttemptedEndPoints.Add(endPoint);
        AttemptTimeouts.Add(timeout);
        if (_failures.TryGetValue(endPoint, out Exception? failure))
        {
            return ValueTask.FromException<IConnection>(failure);
        }

        if (_replies.TryGetValue(endPoint, out byte[][]? frames))
        {
            return ValueTask.FromResult<IConnection>(new FakeJoinConnection(this, frames));
        }

        return ValueTask.FromException<IConnection>(new SocketException((int)SocketError.ConnectionRefused));
    }

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;
}

/// <summary>注入连接：发送即记录 Hello 帧，读侧按预置脚本回帧，脚本耗尽返回 Closed。</summary>
internal sealed class FakeJoinConnection : IConnection
{
    private readonly FakeJoinTransport _owner;
    private readonly Queue<byte[]> _frames;

    internal FakeJoinConnection(FakeJoinTransport owner, IEnumerable<byte[]> frames)
    {
        _owner = owner;
        _frames = new Queue<byte[]>(frames);
    }

    public EndPoint RemoteEndPoint => new IPEndPoint(IPAddress.Loopback, 41000);

    public bool IsOpen => true;

    public ValueTask<FrameReadStatus> ReadFrameAsync(Memory<byte> destination, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (_frames.Count == 0)
        {
            return ValueTask.FromResult(FrameReadStatus.Closed);
        }

        byte[] frame = _frames.Dequeue();
        frame.CopyTo(destination);
        return ValueTask.FromResult(FrameReadStatus.Frame);
    }

    public ValueTask SendAsync(ReadOnlyMemory<byte> frame, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        _owner.RecordSentFrame(frame.ToArray());
        return ValueTask.CompletedTask;
    }

    public void Close(string reason)
    {
        _ = reason;
    }

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;
}
