using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Text;
using Mahjong.Core.Content;
using Mahjong.Core.Content.Tables;
using Mahjong.Core.Protocol;
using Mahjong.Session;
using Mahjong.Session.Network;
using Mahjong.Session.Network.Discovery;
using Mahjong.Session.Replay;
using Mahjong.Tests.Content.Tables;
using Mahjong.Tests.Session.Network.Discovery;
using Mahjong.Tests.Session.Support;
using Xunit;

namespace Mahjong.Tests.Session.Network;

/// <summary>回环网络用例集合：与其它集合并行会互相抢端口与宿主线程，整体串行执行（T-2 §8、D-M2-22）。</summary>
[CollectionDefinition("network-loopback", DisableParallelization = true)]
public sealed class NetworkLoopbackCollection : ICollectionFixture<TableCatalogFixture>
{
}

/// <summary>
/// 握手面（A4/C4）：Hello 全字段、首次 token 全 0、role 0/1、Welcome 六键与 selfSeat、
/// 大厅态 <c>Sync kind 4</c>、token 命中换绑与旧连接关闭、5s 握手窗口，以及握手阶段的坏帧断开。
/// 全部走真实回环（<see cref="TcpSessionHost"/> + 系统分配端口）。
/// </summary>
[Collection("network-loopback")]
public sealed class HandshakeTests
{
    private readonly TableCatalogFixture _tables;

    public HandshakeTests(TableCatalogFixture tables) => _tables = tables;

    [Fact]
    public async Task FirstPlayerWelcome_HasSeatZeroSixSettingsAndThirtyTwoByteToken()
    {
        ContentCatalog content = SessionTestSupport.Content;
        TcpSessionHostOptions options = NetworkTestKit.CreateOptions(content, _tables.Catalog, roomCode: "ROOM42", password: "secret");
        await using TcpSessionHost host = NetworkTestKit.CreateHost(options);
        await using LoopbackClient client = new(host);

        await client.SendAsync(NetworkTestKit.BuildHello(content, roomCode: "ROOM42", password: "secret"));
        WelcomeMessage welcome = await client.ReadWelcomeAsync();

        Assert.Equal((byte)0, welcome.SelfSeat);
        Assert.Equal(HandshakeCodec.PlayerTokenBytes, welcome.PlayerToken.Length);
        Assert.Contains(welcome.PlayerToken, value => value != 0);
        Assert.Equal("ROOM42", welcome.RoomCode);
        Assert.Equal((byte)10, welcome.TickRate);
        Assert.Equal(
            new[]
            {
                HandshakeSettingsKeys.Rules,
                HandshakeSettingsKeys.TurnTimeoutTicks,
                HandshakeSettingsKeys.ResponseTimeoutTicks,
                HandshakeSettingsKeys.SpectatorLimit,
                HandshakeSettingsKeys.OmniscientSpectator,
                HandshakeSettingsKeys.RoomCode,
            },
            welcome.Settings.Select(setting => setting.Key).ToArray());
        Assert.Equal(
            new[] { RulesVersion.Value.ToString(), "600", "150", "8", "0", "ROOM42" },
            welcome.Settings.Select(setting => setting.Value).ToArray());
    }

    [Fact]
    public async Task PlayersGetSeatsInJoinOrder()
    {
        ContentCatalog content = SessionTestSupport.Content;
        TcpSessionHostOptions options = NetworkTestKit.CreateOptions(content, _tables.Catalog);
        await using TcpSessionHost host = NetworkTestKit.CreateHost(options);

        byte[] seats = new byte[3];
        await using LoopbackClient first = new(host);
        await first.SendAsync(NetworkTestKit.BuildHello(content));
        seats[0] = (await first.ReadWelcomeAsync()).SelfSeat;

        await using LoopbackClient second = new(host);
        await second.SendAsync(NetworkTestKit.BuildHello(content));
        seats[1] = (await second.ReadWelcomeAsync()).SelfSeat;

        await using LoopbackClient third = new(host);
        await third.SendAsync(NetworkTestKit.BuildHello(content));
        seats[2] = (await third.ReadWelcomeAsync()).SelfSeat;

        Assert.Equal(new byte[] { 0, 1, 2 }, seats);
        Assert.Equal(3, host.Lobby.PlayerCount);
    }

    [Fact]
    public async Task SpectatorWelcome_HasSeat255AndAllZeroToken()
    {
        ContentCatalog content = SessionTestSupport.Content;
        TcpSessionHostOptions options = NetworkTestKit.CreateOptions(content, _tables.Catalog);
        await using TcpSessionHost host = NetworkTestKit.CreateHost(options);
        await using LoopbackClient client = new(host);

        await client.SendAsync(NetworkTestKit.BuildHello(content, role: HandshakeRoles.Spectator));
        WelcomeMessage welcome = await client.ReadWelcomeAsync();

        Assert.Equal(byte.MaxValue, welcome.SelfSeat);
        Assert.Equal(new byte[HandshakeCodec.PlayerTokenBytes], welcome.PlayerToken);
        Assert.Equal(6, welcome.Settings.Count);
        Assert.Equal(1, host.Spectators.Count);
        SpectatorSlot slot = Assert.Single(host.Spectators.Snapshot());
        Assert.Equal((byte)1, slot.Id);
        Assert.False(slot.Omniscient);
    }

    [Fact]
    public async Task RoomJoinClient_JoinsCandidateWithRoomCodeBackfill()
    {
        ContentCatalog content = SessionTestSupport.Content;
        TcpSessionHostOptions options = NetworkTestKit.CreateOptions(content, _tables.Catalog, roomCode: "ABCDEF");
        await using TcpSessionHost host = NetworkTestKit.CreateHost(options);
        await using TcpTransport transport = new();
        RoomJoinClient client = new(transport, TimeProvider.System, content.ContentHash);

        // ① 带码加入：candidate.RoomCode 回填 Hello，码相同即 Welcome。
        RoomJoinResult result = await client.JoinAsync(
            NetworkTestKit.CreateCandidate(host, roomCode: "ABCDEF"),
            new RoomJoinRequest(Name: "Tester", AvatarId: 3),
            CancellationToken.None);

        Assert.Equal(RoomJoinStatus.Joined, result.Status);
        Assert.Equal(1, result.Attempts);
        Assert.NotNull(result.Connection);
        Assert.True(result.Welcome.HasValue);
        WelcomeMessage welcome = result.Welcome.Value;
        Assert.Equal((byte)0, welcome.SelfSeat);
        Assert.Equal("ABCDEF", welcome.RoomCode);
        Assert.Equal(6, welcome.Settings.Count);

        // ② 空码加入 = 单房通配（CR-M2T2-26）：T-5 §3 的 --join <ip> --game-port <p> 不带房间码，
        // 房主带 --room 时也必须 Welcome，而不是 Reject(6)。
        RoomJoinResult direct = await client.JoinAsync(
            NetworkTestKit.CreateCandidate(host, roomCode: ""),
            new RoomJoinRequest(Name: "DirectJoin", AvatarId: 4),
            CancellationToken.None);

        Assert.Equal(RoomJoinStatus.Joined, direct.Status);
        Assert.Equal(1, direct.Attempts);
        Assert.NotNull(direct.Connection);
        Assert.True(direct.Welcome.HasValue);
        Assert.Equal((byte)1, direct.Welcome.Value.SelfSeat);
        Assert.Equal("ABCDEF", direct.Welcome.Value.RoomCode);

        // ③ 非空且不匹配仍落 6，且 Reject 是终局（不再试下一个端点、不占座）。
        RoomJoinResult wrongRoom = await client.JoinAsync(
            NetworkTestKit.CreateCandidate(host, roomCode: "UVWXYZ"),
            new RoomJoinRequest(Name: "WrongRoom", AvatarId: 5),
            CancellationToken.None);

        Assert.Equal(RoomJoinStatus.Rejected, wrongRoom.Status);
        Assert.Equal(RejectReasons.RoomNotFound, wrongRoom.RejectReason);
        Assert.Equal(1, wrongRoom.Attempts);
        Assert.Null(wrongRoom.Connection);

        // ④ 被拒的连接不占座：再来一个带码连接落到 seat 2（座位在判定内分配，无时序依赖）。
        RoomJoinResult afterReject = await client.JoinAsync(
            NetworkTestKit.CreateCandidate(host, roomCode: "ABCDEF"),
            new RoomJoinRequest(Name: "AfterReject", AvatarId: 6),
            CancellationToken.None);

        Assert.Equal(RoomJoinStatus.Joined, afterReject.Status);
        Assert.NotNull(afterReject.Connection);
        Assert.True(afterReject.Welcome.HasValue);
        Assert.Equal((byte)2, afterReject.Welcome.Value.SelfSeat);

        await afterReject.Connection.DisposeAsync();
        await direct.Connection.DisposeAsync();
        await result.Connection.DisposeAsync();
    }

    [Fact]
    public async Task HandshakeDeadline_ExpiresAtFiveSeconds()
    {
        const long frequency = TimeSpan.TicksPerSecond;
        const int connected = 1000;

        Assert.False(HandshakeTimeouts.HasExpired(connected, connected + (5 * frequency) - 1, frequency, 5));
        Assert.True(HandshakeTimeouts.HasExpired(connected, connected + (5 * frequency), frequency, 5));
        Assert.False(HandshakeTimeouts.HasExpired(connected, connected - 1, frequency, 5));
        Assert.Throws<ArgumentOutOfRangeException>(
            () => HandshakeTimeouts.HasExpired(connected, connected + 1, frequency, 0));

        // 宿主接线（C4）：未握手连接从 ConnectedTimestamp 起满 5s 才由 Pump ⑤ 投 CloseRequest("handshake-timeout")；
        // 断开后读侧 EOF、日志带 reason，不占座也不占观战槽。时间只由注入的假钟推进，不等真实 5s。
        ContentCatalog content = SessionTestSupport.Content;
        ManualTimeProvider clock = new();
        ConcurrentQueue<string> log = new();
        TaskCompletionSource<string> timedOut = new(TaskCreationOptions.RunContinuationsAsynchronously);

        // await using 在本用例尾部释放；此前两个回环连接均已观察到关闭。
        TcpSessionHost host = new(
            NetworkTestKit.CreateOptions(content, _tables.Catalog),
            new TestSessionHostFactory(),
            clock,
            message =>
            {
                log.Enqueue(message);
                if (message.Contains("closed reason=handshake-timeout", StringComparison.Ordinal))
                {
                    timedOut.TrySetResult(message);
                }
            });
        try
        {
            host.Bind(0);
            host.Start();
            await using LoopbackClient silent = new(host);
            await NetworkTestKit.WaitUntilAsync(
                () => host.NextConnectionId == 2,
                "宿主未在超时内登记未握手连接。");

            // 4.999s：窗口未到期。第二条连接投一帧握手前 Command，它被断开即证明宿主线程已跑完这一拍
            // （Pump 的 ①～⑤ 在同一线程顺序执行，⑤ 已用 clock=4.999s 对未握手连接求值）。
            clock.Advance(TimeSpan.FromMilliseconds(4999));
            await using LoopbackClient probe = new(host);
            byte[] commandFrame = new byte[FrameCodec.HeaderBytes + 21];
            int commandLength = FrameCodec.WriteCommand(commandFrame, new CommandMessage(0, 0, (byte)1, 0, 0));
            await probe.SendAsync(commandFrame[..commandLength]);
            await probe.AssertClosedAsync();

            // 读侧仍未 EOF（连接未断开），日志里也没有握手超时行。
            Task<(byte Type, byte[] Payload)?> eof = silent.ReadFrameAsync(CancellationToken.None);
            Task settled = await Task.WhenAny(eof, Task.Delay(TimeSpan.FromMilliseconds(300)));
            Assert.NotSame(eof, settled);
            Assert.DoesNotContain(log, line => line.Contains("handshake-timeout", StringComparison.Ordinal));

            // 5.000s：到期后由 Pump ⑤ 断开；读侧收到 EOF，且此前没有 Reject/Welcome 帧（未握手不分配、不回 Reject）。
            clock.Advance(TimeSpan.FromMilliseconds(1));
            (byte Type, byte[] Payload)? closedFrame = await eof.WaitAsync(NetworkTestKit.FrameTimeout);
            Assert.Null(closedFrame);
            string closeLine = await timedOut.Task.WaitAsync(NetworkTestKit.FrameTimeout);
            Assert.Contains("reason=handshake-timeout", closeLine, StringComparison.Ordinal);
            Assert.Equal(0, host.Lobby.PlayerCount);
            Assert.Equal(0, host.Spectators.Count);
        }
        finally
        {
            await host.DisposeAsync();
        }
    }

    [Fact]
    public async Task CommandBeforeHello_IsClosedWithoutRejectFrame()
    {
        ContentCatalog content = SessionTestSupport.Content;
        TcpSessionHostOptions options = NetworkTestKit.CreateOptions(content, _tables.Catalog);
        await using TcpSessionHost host = NetworkTestKit.CreateHost(options);
        await using LoopbackClient client = new(host);

        byte[] frame = new byte[FrameCodec.HeaderBytes + 21];
        int length = FrameCodec.WriteCommand(frame, new CommandMessage(0, 0, (byte)1, 0, 0));
        await client.SendAsync(frame[..length]);

        await client.AssertClosedAsync();
        Assert.Equal(0, host.Lobby.PlayerCount);
        Assert.Equal(0, host.Spectators.Count);
    }

    [Fact]
    public async Task LobbySyncAfterJoin_CarriesFiveFieldsAndHostSeat()
    {
        ContentCatalog content = SessionTestSupport.Content;
        TcpSessionHostOptions options = NetworkTestKit.CreateOptions(content, _tables.Catalog);
        await using TcpSessionHost host = NetworkTestKit.CreateHost(options);
        await using LoopbackClient client = new(host);

        await client.SendAsync(NetworkTestKit.BuildHello(content));
        await client.ReadWelcomeAsync();

        (byte type, byte[] payload) = await client.ExpectFrameAsync();
        Assert.Equal(FrameTypes.Sync, type);
        Assert.Equal(SyncKinds.Lobby, payload[0]);
        Assert.Equal(LobbyStatePayload.PayloadBytes, payload.Length - SyncEncoder.KindBytes);
        Assert.Equal(
            new byte[] { LobbyStates.Waiting, 1, LobbyStatePayload.SeatCount, 0, 0, 0 },
            payload[SyncEncoder.KindBytes..]);
        Assert.Equal((byte)0, host.Lobby.HostSeat);
    }

    [Fact]
    public async Task ReconnectTokenRebindsSeatAndClosesOldConnection()
    {
        ContentCatalog content = SessionTestSupport.Content;
        TcpSessionHostOptions options = NetworkTestKit.CreateOptions(content, _tables.Catalog);
        await using TcpSessionHost host = NetworkTestKit.CreateHost(options);

        await using LoopbackClient original = new(host);
        await original.SendAsync(NetworkTestKit.BuildHello(content));
        WelcomeMessage firstWelcome = await original.ReadWelcomeAsync();

        await using LoopbackClient returning = new(host);
        await returning.SendAsync(NetworkTestKit.BuildHello(content, playerToken: firstWelcome.PlayerToken));
        WelcomeMessage secondWelcome = await returning.ReadWelcomeAsync();

        Assert.Equal(firstWelcome.SelfSeat, secondWelcome.SelfSeat);
        Assert.Equal(firstWelcome.PlayerToken, secondWelcome.PlayerToken);
        Assert.Equal(1, host.Lobby.PlayerCount);
        await original.AssertClosedAsync();
    }
}

/// <summary>回环测试支撑：宿主组装、Hello 组帧与房间候选构造。</summary>
internal static class NetworkTestKit
{
    internal static readonly TimeSpan FrameTimeout = TimeSpan.FromSeconds(15);

    /// <summary>轮询等待宿主线程达到某个可观测状态；超时抛 <see cref="TimeoutException"/>，不用固定 sleep 造时序。</summary>
    /// <param name="condition">状态谓词，只读宿主已公开/已内部共享的字段。</param>
    /// <param name="failure">超时信息。</param>
    internal static async Task WaitUntilAsync(Func<bool> condition, string failure)
    {
        DateTime deadline = DateTime.UtcNow + FrameTimeout;
        while (!condition())
        {
            if (DateTime.UtcNow >= deadline)
            {
                throw new TimeoutException(failure);
            }

            await Task.Delay(5).ConfigureAwait(false);
        }
    }

    internal static TcpSessionHostOptions CreateOptions(
        ContentCatalog content,
        TableCatalog tables,
        string roomCode = "",
        string password = "",
        int spectatorLimit = 8,
        bool omniscient = false) =>
        new(roomCode, password, Template: null, content, tables, spectatorLimit, omniscient);

    internal static TcpSessionHost CreateHost(
        TcpSessionHostOptions options,
        ISessionHostFactory? factory = null,
        List<string>? log = null)
    {
        TcpSessionHost host = new(options, factory ?? new TestSessionHostFactory(), TimeProvider.System, message => log?.Add(message));
        host.Bind(0);
        host.Start();
        return host;
    }

    internal static RoomCandidate CreateCandidate(TcpSessionHost host, string roomCode, bool compatible = true)
    {
        IPEndPoint endPoint = new(IPAddress.Loopback, host.Port);
        return new RoomCandidate(
            endPoint,
            roomCode,
            "Test Room",
            "Test Host",
            0,
            4,
            (ushort)host.Port,
            ProtocolVersion.Value,
            RulesVersion.Value,
            SessionTestSupport.Content.ContentHash,
            10,
            false,
            false,
            compatible,
            compatible ? string.Empty : "incompatible.protocol",
            0)
        {
            EndPoints = [endPoint],
            RoomId = new byte[16],
        };
    }

    internal static byte[] BuildHello(
        ContentCatalog content,
        byte[]? playerToken = null,
        byte role = HandshakeRoles.Player,
        string roomCode = "",
        string password = "",
        string name = "Tester",
        ushort avatarId = 7,
        ushort? protocolVersion = null,
        ushort? rulesVersion = null,
        byte[]? contentHash = null,
        byte voiceGender = VoiceGenders.Female)
    {
        HelloMessage hello = new(
            protocolVersion ?? ProtocolVersion.Value,
            rulesVersion ?? RulesVersion.Value,
            contentHash ?? content.ContentHash.ToArray(),
            playerToken ?? new byte[HandshakeCodec.PlayerTokenBytes],
            role,
            roomCode,
            password,
            name,
            avatarId,
            voiceGender);
        int payloadBytes = HandshakeCodec.MinHelloPayloadBytes
            + Encoding.UTF8.GetByteCount(roomCode)
            + Encoding.UTF8.GetByteCount(password)
            + Encoding.UTF8.GetByteCount(name);
        byte[] frame = new byte[FrameCodec.HeaderBytes + payloadBytes];
        int written = HandshakeCodec.WriteHello(frame, hello);
        return written == frame.Length ? frame : frame[..written];
    }
}

/// <summary>真实回环连接：按帧写、按帧读，读不到（EOF）时返回 null。</summary>
internal sealed class LoopbackClient : IAsyncDisposable
{
    private readonly TcpClient _client;
    private readonly NetworkStream _stream;

    internal LoopbackClient(TcpSessionHost host)
    {
        _client = new TcpClient();
        _client.Connect(IPAddress.Loopback, host.Port);
        _stream = _client.GetStream();
    }

    internal async Task SendAsync(ReadOnlyMemory<byte> frame) =>
        await _stream.WriteAsync(frame).ConfigureAwait(false);

    internal async Task<(byte Type, byte[] Payload)?> ReadFrameAsync(CancellationToken cancellationToken)
    {
        byte[] header = new byte[FrameCodec.LengthPrefixBytes];
        if (!await TryReadExactlyAsync(header, cancellationToken).ConfigureAwait(false))
        {
            return null;
        }

        int length = (int)BinaryPrimitives.ReadUInt32LittleEndian(header);
        byte[] body = new byte[length];
        if (!await TryReadExactlyAsync(body, cancellationToken).ConfigureAwait(false))
        {
            return null;
        }

        return (body[0], body[1..]);
    }

    public ValueTask DisposeAsync()
    {
        _stream.Dispose();
        _client.Dispose();
        return ValueTask.CompletedTask;
    }

    private async Task<bool> TryReadExactlyAsync(Memory<byte> buffer, CancellationToken cancellationToken)
    {
        try
        {
            await _stream.ReadExactlyAsync(buffer, cancellationToken).ConfigureAwait(false);
            return true;
        }
        catch (EndOfStreamException)
        {
            return false;
        }
    }
}

/// <summary>回环连接上的帧读取断言：Welcome/Reject 解析、读到关闭。</summary>
internal static class LoopbackClientExtensions
{
    internal static async Task<(byte Type, byte[] Payload)> ExpectFrameAsync(this LoopbackClient client)
    {
        using CancellationTokenSource timeout = new(NetworkTestKit.FrameTimeout);
        return await client.ReadFrameAsync(timeout.Token).ConfigureAwait(false)
            ?? throw new InvalidOperationException("连接在预期帧之前被关闭。");
    }

    internal static async Task<WelcomeMessage> ReadWelcomeAsync(this LoopbackClient client)
    {
        (byte type, byte[] payload) = await client.ExpectFrameAsync().ConfigureAwait(false);
        Assert.Equal(FrameTypes.Welcome, type);
        Assert.True(HandshakeReader.TryReadWelcome(payload, out WelcomeMessage welcome));
        return welcome;
    }

    internal static async Task<byte> ReadRejectAsync(this LoopbackClient client)
    {
        (byte type, byte[] payload) = await client.ExpectFrameAsync().ConfigureAwait(false);
        Assert.Equal(FrameTypes.Reject, type);
        Assert.True(HandshakeReader.TryReadReject(payload, out byte reason));
        return reason;
    }

    internal static async Task AssertClosedAsync(this LoopbackClient client)
    {
        using CancellationTokenSource timeout = new(NetworkTestKit.FrameTimeout);
        while (true)
        {
            (byte Type, byte[] Payload)? frame = await client.ReadFrameAsync(timeout.Token).ConfigureAwait(false);
            if (frame is null)
            {
                return;
            }
        }
    }
}

/// <summary>会话工厂替身：用真实 <see cref="NetworkSessionFactory"/> 建同构权威会话并记录每次配置。</summary>
internal sealed class TestSessionHostFactory : ISessionHostFactory
{
    private readonly List<SessionConfig> _configs = [];
    private readonly List<GameSession> _sessions = [];

    internal IReadOnlyList<SessionConfig> Configs => _configs;

    internal IReadOnlyList<GameSession> Sessions => _sessions;

    public GameSession Create(
        SessionConfig config,
        ContentCatalog content,
        TableCatalog tables,
        ulong seed,
        Mahjong.Session.Sync.ISyncRecorder? recorder,
        string replayId)
    {
        GameSession session = NetworkSessionFactory.Create(config, content, tables, seed, recorder, replayId);
        _configs.Add(config);
        _sessions.Add(session);
        return session;
    }
}
