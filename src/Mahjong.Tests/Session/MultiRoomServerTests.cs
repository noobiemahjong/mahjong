using System.Buffers.Binary;
using System.Net.Sockets;
using Mahjong.Core.Content;
using Mahjong.Core.Content.Tables;
using Mahjong.Core.Protocol;
using Mahjong.Core.Rules;
using Mahjong.Session;
using Mahjong.Session.Network;
using Mahjong.Session.Sync;
using Mahjong.Tests.Support;
using Xunit;

namespace Mahjong.Tests.Session;

public sealed class MultiRoomServerTests
{
    private static readonly Lazy<ContentCatalog> ContentHolder =
        new(static () => ContentCatalog.Load(RepoPaths.ContentDirectory));

    private static readonly Lazy<TableCatalog> TablesHolder =
        new(static () => TableCatalog.Load(RepoPaths.TablesDirectory));

    private static ContentCatalog Content => ContentHolder.Value;

    private static TableCatalog Tables => TablesHolder.Value;

    [Fact]
    public void RoomCodeGenerator_GeneratesSixValidChars_ExcludesAmbiguous()
    {
        for (int i = 0; i < 200; i++)
        {
            string code = RoomCodeGenerator.Generate();
            Assert.Equal(RoomCodeGenerator.Length, code.Length);
            Assert.True(RoomCodeGenerator.IsValid(code));
            Assert.True(RoomCodeGenerator.IsValid(code.ToLowerInvariant()));
            Assert.DoesNotContain('0', code);
            Assert.DoesNotContain('O', code);
            Assert.DoesNotContain('1', code);
            Assert.DoesNotContain('I', code);
        }

        Assert.False(RoomCodeGenerator.IsValid("AB0CD2"));
        Assert.False(RoomCodeGenerator.IsValid("ABOCD2"));
        Assert.False(RoomCodeGenerator.IsValid("AB1CD2"));
        Assert.False(RoomCodeGenerator.IsValid("ABICD2"));
        Assert.False(RoomCodeGenerator.IsValid("SHORT"));
    }

    [Fact]
    public void RoomManager_CodeCollisionRetriesUpToFiveTimes_AndFailsOnExhaustion()
    {
        var clock = new FakeClock();
        Queue<string> codes = new(["AAAAAA", "AAAAAA", "AAAAAA", "AAAAAA", "AAAAAA", "BBBBBB", "AAAAAA"]);
        using var manager = new RoomManager(
            Content,
            Tables,
            new TestSessionFactory(),
            clock,
            _ => { },
            new RoomManagerOptions(MaxCodeGenerationAttempts: 5),
            codeGenerator: () => codes.Dequeue());

        RoomCreateResult first = manager.Create(new RoomCreateRequest("First"));
        Assert.True(first.Succeeded);
        Assert.Equal("AAAAAA", first.Room!.RoomCode);

        // 连续 4 次撞码后第 5 次成功拿到 BBBBBB。
        RoomCreateResult second = manager.Create(new RoomCreateRequest("Second"));
        Assert.True(second.Succeeded);
        Assert.Equal("BBBBBB", second.Room!.RoomCode);

        // 大小写不敏感查找。
        Assert.Same(first.Room, manager.Find("aaaaaa"));
        Assert.Same(second.Room, manager.Find(" bBbBbB "));

        // 第 3 次建房只剩撞码（模拟连续 5 次冲突），返回 CodeConflict。
        using var exhausted = new RoomManager(
            Content,
            Tables,
            new TestSessionFactory(),
            clock,
            _ => { },
            new RoomManagerOptions(MaxCodeGenerationAttempts: 5),
            codeGenerator: () => "ZZZZZZ");

        Assert.True(exhausted.Create(new RoomCreateRequest("Seed")).Succeeded);
        RoomCreateResult conflict = exhausted.Create(new RoomCreateRequest("Conflict"));
        Assert.False(conflict.Succeeded);
        Assert.Equal(RoomCreateError.CodeConflict, conflict.Error);
    }

    [Fact]
    public void RoomManager_CreatePersistsCustomMatchRules_AndValidatesMaxPlayers()
    {
        var clock = new FakeClock();
        using var manager = new RoomManager(Content, Tables, new TestSessionFactory(), clock, _ => { });

        RoomCreateResult bad = manager.Create(new RoomCreateRequest("Bad", MaxPlayers: 5));
        Assert.False(bad.Succeeded);
        Assert.Equal(RoomCreateError.InvalidRequest, bad.Error);

        var rules = new MatchRules(
            new JokerRule(JokerMode.FlipIndicator, null),
            TilePoolMode.NoHonors108,
            TotalRounds: 16,
            HorseCount: 6);
        RoomCreateResult ok = manager.Create(new RoomCreateRequest("广东16局", Password: "pw", MaxPlayers: 4, Rules: rules));
        Assert.True(ok.Succeeded);
        Assert.NotNull(ok.HostToken);

        RoomSummary summary = Assert.Single(manager.List(RoomLifecycleState.Created));
        Assert.Equal("广东16局", summary.Name);
        Assert.True(summary.HasPassword);
        Assert.Equal(rules, summary.Rules);
    }

    [Fact]
    public void RoomManager_CreatedRoomExpiresAfter60s_WhenNoHumanJoins()
    {
        var clock = new FakeClock();
        using var manager = new RoomManager(
            Content,
            Tables,
            new TestSessionFactory(),
            clock,
            _ => { },
            new RoomManagerOptions(CreatedGraceSeconds: 60));

        RoomCreateResult created = manager.Create(new RoomCreateRequest("Grace"));
        string code = created.Room!.RoomCode;

        clock.Advance(TimeSpan.FromSeconds(59));
        manager.PumpAll();
        Assert.NotNull(manager.Find(code));
        Assert.Equal(RoomLifecycleState.Created, created.Room.State);

        clock.Advance(TimeSpan.FromSeconds(1));
        manager.PumpAll();
        Assert.Null(manager.Find(code));
        Assert.Equal(0, manager.ActiveCount);
        Assert.Equal(RoomLifecycleState.Closed, created.Room.State);
    }

    [Fact]
    public void LobbyState_LeaveReassignsHost_OnlyWhenEnabled()
    {
        var lan = new LobbyState();
        Assert.True(lan.Join(0));
        Assert.True(lan.Join(1));
        Assert.Equal(0, lan.HostSeat);
        Assert.True(lan.Leave(0));
        Assert.Equal(0, lan.HostSeat);

        var server = new LobbyState();
        Assert.True(server.Join(0));
        Assert.True(server.Join(2));
        Assert.Equal(0, server.HostSeat);
        Assert.True(server.Leave(0, reassignHost: true));
        Assert.Equal(2, server.HostSeat);
        Assert.True(server.Leave(2, reassignHost: true));
        Assert.Equal(LobbyStatePayload.NoHost, server.HostSeat);
    }

    [Fact]
    public void RoomManager_WaitingIdleReclaimsAfter10Minutes_AndHostReassigns()
    {
        var clock = new FakeClock();
        using var manager = new RoomManager(
            Content,
            Tables,
            new TestSessionFactory(),
            clock,
            _ => { },
            new RoomManagerOptions(CreatedGraceSeconds: 60, WaitingIdleSeconds: 600, HandshakeTimeoutSeconds: 0));

        RoomCreateResult created = manager.Create(new RoomCreateRequest("Waiting"));
        ManagedRoom room = created.Room!;

        var c0 = new FakeConnection();
        var c1 = new FakeConnection();
        Assert.True(room.Host.EnqueueRoutedConnection(c0, FrameTypes.Hello, BuildHelloPayload(room.RoomCode.ToLowerInvariant())));
        Assert.True(room.Host.EnqueueRoutedConnection(c1, FrameTypes.Hello, BuildHelloPayload(room.RoomCode)));
        manager.PumpAll();

        Assert.Equal(RoomLifecycleState.Waiting, room.State);
        Assert.Equal(0, room.Host.LobbySnapshot.HostSeat);
        Assert.Equal(2, room.Host.ConnectedHumanCount);

        // 房主离房 → 顺延给座位 1。
        c0.SimulatePeerClose();
        WaitUntil(() => { manager.PumpAll(); return room.Host.ConnectedHumanCount == 1; });
        Assert.Equal(1, room.Host.LobbySnapshot.HostSeat);

        // 最后一名真人离房 → 进入 Waiting 空置计时。
        c1.SimulatePeerClose();
        WaitUntil(() => { manager.PumpAll(); return room.Host.ConnectedHumanCount == 0; });
        Assert.Equal(LobbyStatePayload.NoHost, room.Host.LobbySnapshot.HostSeat);

        clock.Advance(TimeSpan.FromSeconds(599));
        manager.PumpAll();
        Assert.NotNull(manager.Find(room.RoomCode));

        clock.Advance(TimeSpan.FromSeconds(1));
        manager.PumpAll();
        Assert.Null(manager.Find(room.RoomCode));
        Assert.Equal(RoomLifecycleState.Closed, room.State);
    }

    [Fact]
    public void RoomManager_DefaultOptions_ClosesEmptyWaitingRoomImmediately()
    {
        var clock = new FakeClock();
        using var manager = new RoomManager(
            Content,
            Tables,
            new TestSessionFactory(),
            clock,
            _ => { },
            new RoomManagerOptions(HandshakeTimeoutSeconds: 0));

        RoomCreateResult created = manager.Create(new RoomCreateRequest("EmptyImmediate"));
        ManagedRoom room = created.Room!;
        var c0 = new FakeConnection();
        Assert.True(room.Host.EnqueueRoutedConnection(c0, FrameTypes.Hello, BuildHelloPayload(room.RoomCode)));
        manager.PumpAll();
        Assert.Equal(RoomLifecycleState.Waiting, room.State);
        Assert.Equal(1, room.Host.ConnectedHumanCount);

        c0.SimulatePeerClose();
        WaitUntil(() => { manager.PumpAll(); return manager.Find(room.RoomCode) is null; });
        Assert.Empty(manager.List());
        Assert.Equal(RoomLifecycleState.Closed, room.State);
    }

    [Fact]
    public void RoomManager_StartRequiresValidHostTokenAndPlayers_AndD13DestroysWhenAllHumansLeave()
    {
        var clock = new FakeClock();
        using var manager = new RoomManager(
            Content,
            Tables,
            new TestSessionFactory(),
            clock,
            _ => { },
            new RoomManagerOptions(HandshakeTimeoutSeconds: 0));

        RoomCreateResult created = manager.Create(new RoomCreateRequest("D13"));
        ManagedRoom room = created.Room!;
        string code = room.RoomCode;

        Assert.Equal(RoomStartError.Unauthorized, manager.Start(code, "wrong").Error);
        Assert.Equal(RoomStartError.InvalidState, manager.Start(code, created.HostToken).Error);

        // 3 真人 + 1 观战入房；开局后第 4 座由 Bot 补位。
        var p0 = new FakeConnection();
        var p1 = new FakeConnection();
        var p2 = new FakeConnection();
        var spec = new FakeConnection();
        Assert.True(room.Host.EnqueueRoutedConnection(p0, FrameTypes.Hello, BuildHelloPayload(code)));
        Assert.True(room.Host.EnqueueRoutedConnection(p1, FrameTypes.Hello, BuildHelloPayload(code)));
        Assert.True(room.Host.EnqueueRoutedConnection(p2, FrameTypes.Hello, BuildHelloPayload(code)));
        Assert.True(room.Host.EnqueueRoutedConnection(spec, FrameTypes.Hello, BuildHelloPayload(code, role: HandshakeRoles.Spectator)));
        manager.PumpAll();

        Assert.Equal(3, room.Host.ConnectedHumanCount);
        Assert.Equal(1, room.Host.ConnectedSpectatorCount);

        Assert.True(manager.Start(code, created.HostToken).Succeeded);
        manager.PumpAll();
        Assert.Equal(RoomLifecycleState.Playing, room.State);
        Assert.True(room.Host.IsPlaying);

        // 仍有 1 名真人在线时，房间不销毁。
        p0.SimulatePeerClose();
        p1.SimulatePeerClose();
        WaitUntil(() => { manager.PumpAll(); return room.Host.ConnectedHumanCount == 1; });
        Assert.NotNull(manager.Find(code));
        Assert.Equal(RoomLifecycleState.Playing, room.State);

        // 最后一名真人也离线（D13）：立即销毁房间并断开观战者。
        p2.SimulatePeerClose();
        WaitUntil(() => { manager.PumpAll(); return manager.Find(code) is null; });
        Assert.Equal(RoomLifecycleState.Closed, room.State);
        Assert.False(spec.IsOpen);
    }

    [Fact]
    public void RoomManager_ConcurrentCreateJoinClose_IsThreadSafe()
    {
        var clock = new FakeClock();
        using var manager = new RoomManager(
            Content,
            Tables,
            new TestSessionFactory(),
            clock,
            _ => { },
            new RoomManagerOptions(MaxRooms: 64));

        List<string> createdCodes = [];
        object listGate = new();
        Parallel.For(0, 32, i =>
        {
            RoomCreateResult res = manager.Create(new RoomCreateRequest($"R{i}"));
            Assert.True(res.Succeeded);
            string code = res.Room!.RoomCode;
            Assert.True(manager.Join(code, null, HandshakeRoles.Player).Succeeded);
            lock (listGate)
            {
                createdCodes.Add(code);
            }
        });

        Assert.Equal(32, manager.ActiveCount);
        Parallel.ForEach(createdCodes, code => Assert.True(manager.Close(code, "test")));
        Assert.Equal(0, manager.ActiveCount);
    }

    [Fact]
    public async Task MultiRoomTcpHost_RoutesByRoomCode_CaseInsensitive_AndRejectsInvalidVersionOrCode()
    {
        using var manager = new RoomManager(
            Content,
            Tables,
            new TestSessionFactory(),
            TimeProvider.System,
            _ => { });
        await using var host = new MultiRoomTcpHost(manager, TimeProvider.System, _ => { });
        host.Bind(0);
        host.Start();

        RoomCreateResult r1 = manager.Create(new RoomCreateRequest("Room1"));
        RoomCreateResult r2 = manager.Create(new RoomCreateRequest("Room2"));
        Assert.True(r1.Succeeded && r2.Succeeded);

        string code1 = r1.Room!.RoomCode;
        string code2 = r2.Room!.RoomCode;

        using TcpClient client1 = await ConnectAsync(host.Port);
        using TcpClient client2 = await ConnectAsync(host.Port);

        await SendFrameAsync(client1, FrameTypes.Hello, BuildHelloPayload(code1.ToLowerInvariant()));
        await SendFrameAsync(client2, FrameTypes.Hello, BuildHelloPayload(code2));

        (byte t1, byte[] p1) = await ReadFrameAsync(client1);
        (byte t2, byte[] p2) = await ReadFrameAsync(client2);
        Assert.Equal(FrameTypes.Welcome, t1);
        Assert.Equal(FrameTypes.Welcome, t2);
        Assert.Equal(0, p1[0]);
        Assert.Equal(0, p2[0]);

        Assert.Equal(1, r1.Room.Host.ConnectedHumanCount);
        Assert.Equal(1, r2.Room.Host.ConnectedHumanCount);

        // 不存在的房间码 → Reject(6)。
        using TcpClient badRoom = await ConnectAsync(host.Port);
        await SendFrameAsync(badRoom, FrameTypes.Hello, BuildHelloPayload("NOPE99"));
        (byte tr, byte[] pr) = await ReadFrameAsync(badRoom);
        Assert.Equal(FrameTypes.Reject, tr);
        Assert.Equal(RejectReasons.RoomNotFound, pr[0]);

        // 协议版本不匹配 → Reject(0)。
        using TcpClient badProto = await ConnectAsync(host.Port);
        await SendFrameAsync(badProto, FrameTypes.Hello, BuildHelloPayload(code1, protocolVersion: (ushort)(ProtocolVersion.Value + 1)));
        (byte tp, byte[] pp) = await ReadFrameAsync(badProto);
        Assert.Equal(FrameTypes.Reject, tp);
        Assert.Equal(RejectReasons.Protocol, pp[0]);

        // 规则版本不匹配 → Reject(1)。
        using TcpClient badRules = await ConnectAsync(host.Port);
        await SendFrameAsync(badRules, FrameTypes.Hello, BuildHelloPayload(code1, rulesVersion: (ushort)(RulesVersion.Value + 1)));
        (byte trv, byte[] prv) = await ReadFrameAsync(badRules);
        Assert.Equal(FrameTypes.Reject, trv);
        Assert.Equal(RejectReasons.Rules, prv[0]);

        // 内容哈希不匹配 → Reject(2)。
        using TcpClient badHash = await ConnectAsync(host.Port);
        byte[] wrongHash = new byte[HandshakeCodec.ContentHashBytes];
        wrongHash[0] = 0xAA;
        await SendFrameAsync(badHash, FrameTypes.Hello, BuildHelloPayload(code1, contentHash: wrongHash));
        (byte th, byte[] ph) = await ReadFrameAsync(badHash);
        Assert.Equal(FrameTypes.Reject, th);
        Assert.Equal(RejectReasons.Content, ph[0]);
    }

    [Fact]
    public async Task RoomManagerOptions_DefaultsTo20Hz_WithScaledTimeoutsAndWelcomeSettings()
    {
        var defaults = new RoomManagerOptions();
        Assert.Equal(20, defaults.TickRate);
        Assert.Equal(1200, defaults.TurnTimeoutTicks);
        Assert.Equal(300, defaults.ResponseTimeoutTicks);
        Assert.Equal(500, defaults.RoundContinueTimeoutTicks);
        Assert.Equal(600, defaults.GraceTicks);

        using var manager = new RoomManager(
            Content,
            Tables,
            new TestSessionFactory(),
            TimeProvider.System,
            _ => { });
        await using var host = new MultiRoomTcpHost(manager, TimeProvider.System, _ => { });
        host.Bind(0);
        host.Start();

        RoomCreateResult created = manager.Create(new RoomCreateRequest("Hz20"));
        Assert.True(created.Succeeded);

        using TcpClient client = await ConnectAsync(host.Port);
        await SendFrameAsync(client, FrameTypes.Hello, BuildHelloPayload(created.Room!.RoomCode));

        (byte type, byte[] payload) = await ReadFrameAsync(client);
        Assert.Equal(FrameTypes.Welcome, type);
        Assert.True(HandshakeReader.TryReadWelcome(payload, out WelcomeMessage welcome));
        Assert.Equal(20, welcome.TickRate);
        Assert.Contains(welcome.Settings, entry => entry.Key == HandshakeSettingsKeys.TurnTimeoutTicks && entry.Value == "1200");
        Assert.Contains(welcome.Settings, entry => entry.Key == HandshakeSettingsKeys.ResponseTimeoutTicks && entry.Value == "300");
    }

    private static byte[] BuildHelloPayload(
        string roomCode,
        byte role = HandshakeRoles.Player,
        string password = "",
        ushort? protocolVersion = null,
        ushort? rulesVersion = null,
        byte[]? contentHash = null)
    {
        var hello = new HelloMessage(
            protocolVersion ?? ProtocolVersion.Value,
            rulesVersion ?? RulesVersion.Value,
            contentHash ?? Content.ContentHash.ToArray(),
            new byte[HandshakeCodec.PlayerTokenBytes],
            role,
            roomCode,
            password,
            "Tester",
            1,
            VoiceGenders.Female);
        byte[] frame = new byte[FrameCodec.MaxFrameBytes];
        int written = HandshakeCodec.WriteHello(frame, hello);
        return frame[FrameCodec.HeaderBytes..written];
    }

    private static async Task<TcpClient> ConnectAsync(int port)
    {
        var client = new TcpClient();
        await client.ConnectAsync("127.0.0.1", port);
        return client;
    }

    private static async Task SendFrameAsync(TcpClient client, byte frameType, byte[] payload)
    {
        byte[] frame = new byte[FrameCodec.HeaderBytes + payload.Length];
        BinaryPrimitives.WriteUInt32LittleEndian(frame, (uint)(1 + payload.Length));
        frame[4] = frameType;
        payload.CopyTo(frame.AsSpan(FrameCodec.HeaderBytes));
        await client.GetStream().WriteAsync(frame);
    }

    private static async Task<(byte Type, byte[] Payload)> ReadFrameAsync(TcpClient client)
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        NetworkStream stream = client.GetStream();
        byte[] header = new byte[4];
        await ReadExactAsync(stream, header, cts.Token);
        uint length = BinaryPrimitives.ReadUInt32LittleEndian(header);
        byte[] body = new byte[length];
        await ReadExactAsync(stream, body, cts.Token);
        return (body[0], body[1..]);
    }

    private static async Task ReadExactAsync(NetworkStream stream, byte[] buffer, CancellationToken token)
    {
        int offset = 0;
        while (offset < buffer.Length)
        {
            int read = await stream.ReadAsync(buffer.AsMemory(offset), token);
            Assert.True(read > 0, "Unexpected EOF from server.");
            offset += read;
        }
    }

    private static void WaitUntil(Func<bool> condition, int timeoutMs = 3000)
    {
        long start = Environment.TickCount64;
        while (!condition())
        {
            if (Environment.TickCount64 - start > timeoutMs)
            {
                throw new TimeoutException("Condition was not satisfied in time.");
            }

            Thread.Sleep(10);
        }
    }

    private sealed class TestSessionFactory : ISessionHostFactory
    {
        public GameSession Create(
            SessionConfig config,
            ContentCatalog content,
            TableCatalog tables,
            ulong seed,
            ISyncRecorder? recorder,
            string replayId) =>
            NetworkSessionFactory.Create(config, content, tables, seed, recorder, replayId);
    }

    private sealed class FakeClock : TimeProvider
    {
        private long _timestamp;
        private DateTimeOffset _utcNow = new(2026, 12, 25, 0, 0, 0, TimeSpan.Zero);

        public override long TimestampFrequency => TimeSpan.TicksPerSecond;

        public override long GetTimestamp() => Interlocked.Read(ref _timestamp);

        public override DateTimeOffset GetUtcNow() => _utcNow;

        public void Advance(TimeSpan delta)
        {
            Interlocked.Add(ref _timestamp, delta.Ticks);
            _utcNow += delta;
        }
    }

    private sealed class FakeConnection : IConnection
    {
        private readonly TaskCompletionSource _closed = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int _isOpen = 1;

        public System.Net.EndPoint RemoteEndPoint { get; } = new System.Net.IPEndPoint(System.Net.IPAddress.Loopback, 12345);

        public bool IsOpen => Volatile.Read(ref _isOpen) != 0;

        public void SimulatePeerClose() => _closed.TrySetResult();

        public async ValueTask<FrameReadStatus> ReadFrameAsync(Memory<byte> destination, CancellationToken cancellationToken)
        {
            using CancellationTokenRegistration reg = cancellationToken.Register(static state =>
                ((TaskCompletionSource)state!).TrySetResult(), _closed);
            await _closed.Task.ConfigureAwait(false);
            return FrameReadStatus.Closed;
        }

        public ValueTask SendAsync(ReadOnlyMemory<byte> frame, CancellationToken cancellationToken) =>
            ValueTask.CompletedTask;

        public void Close(string reason)
        {
            Volatile.Write(ref _isOpen, 0);
            _closed.TrySetResult();
        }

        public ValueTask DisposeAsync()
        {
            Close("dispose");
            return ValueTask.CompletedTask;
        }
    }
}
