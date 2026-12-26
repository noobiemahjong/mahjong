using System.Buffers.Binary;
using System.Net;
using System.Net.Http.Json;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using Mahjong.Core.Content;
using Mahjong.Core.Content.Tables;
using Mahjong.Core.Protocol;
using Mahjong.Server.Http;
using Mahjong.Session;
using Mahjong.Session.Network;
using Mahjong.Session.Network.Discovery;
using Mahjong.Session.Sync;
using Mahjong.Tests.Support;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Mahjong.Tests.Server;

public sealed class ServerWebSocketTests
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    private static readonly Lazy<ContentCatalog> ContentHolder =
        new(static () => ContentCatalog.Load(RepoPaths.ContentDirectory));

    private static readonly Lazy<TableCatalog> TablesHolder =
        new(static () => TableCatalog.Load(RepoPaths.TablesDirectory));

    private static ContentCatalog Content => ContentHolder.Value;

    private static TableCatalog Tables => TablesHolder.Value;

    [Fact]
    public async Task SinglePort_HttpAndWebSocket_RoomLifecycle_StartAndSyncBatch()
    {
        await using var harness = await WsServerHarness.StartAsync(
            new ServerHttpOptions(HttpPort: 0, TcpPort: 0));
        Assert.Equal(0, harness.Host.Port);

        HttpResponseMessage createResp = await harness.Client.PostAsJsonAsync(
            "/rooms",
            new CreateRoomHttpRequest(Name: "ws-room", MaxPlayers: 4),
            JsonOptions);
        Assert.Equal(HttpStatusCode.OK, createResp.StatusCode);
        CreateRoomHttpResponse? created = await createResp.Content.ReadFromJsonAsync<CreateRoomHttpResponse>(JsonOptions);
        Assert.NotNull(created);
        Assert.NotNull(created.WsUrl);
        Assert.StartsWith("ws://127.0.0.1:", created.WsUrl, StringComparison.Ordinal);
        Assert.EndsWith("/ws", created.WsUrl, StringComparison.Ordinal);

        var joiner = new RoomJoinClient(new TcpTransport(), TimeProvider.System, Content.ContentHash);
        RoomJoinResult p1 = await joiner.JoinAsync(
            CreateWsCandidate(created.RoomCode, created.WsUrl),
            new RoomJoinRequest(Name: "P1", Role: HandshakeRoles.Player),
            CancellationToken.None);
        Assert.Equal(RoomJoinStatus.Joined, p1.Status);
        Assert.NotNull(p1.Welcome);
        Assert.NotNull(p1.Connection);
        await using IConnection conn1 = p1.Connection;

        HttpResponseMessage joinPreflight = await harness.Client.PostAsJsonAsync(
            $"/rooms/{created.RoomCode}/join",
            new JoinRoomHttpRequest(Role: HandshakeRoles.Player),
            JsonOptions);
        Assert.Equal(HttpStatusCode.OK, joinPreflight.StatusCode);
        JoinRoomHttpResponse? joinData = await joinPreflight.Content.ReadFromJsonAsync<JoinRoomHttpResponse>(JsonOptions);
        Assert.NotNull(joinData);
        Assert.Equal(created.WsUrl, joinData.WsUrl);

        RoomJoinResult p2 = await joiner.JoinAsync(
            CreateWsCandidate(joinData.RoomCode, joinData.WsUrl!),
            new RoomJoinRequest(Name: "P2", Role: HandshakeRoles.Player),
            CancellationToken.None);
        Assert.Equal(RoomJoinStatus.Joined, p2.Status);
        Assert.NotNull(p2.Connection);
        await using IConnection conn2 = p2.Connection;

        HttpResponseMessage startResp = await harness.Client.PostAsJsonAsync(
            $"/rooms/{created.RoomCode}/start",
            new StartRoomHttpRequest(created.HostToken),
            JsonOptions);
        Assert.Equal(HttpStatusCode.OK, startResp.StatusCode);

        Assert.True(await WaitForFrameTypeAsync(conn1, FrameTypes.SyncBatch, TimeSpan.FromSeconds(5)));
        Assert.True(await WaitForFrameTypeAsync(conn2, FrameTypes.SyncBatch, TimeSpan.FromSeconds(5)));
    }

    [Fact]
    public async Task WebSocket_VersionMismatch_And_RoomNotFound_ReturnsReject()
    {
        await using var harness = await WsServerHarness.StartAsync(
            new ServerHttpOptions(HttpPort: 0, TcpPort: 0));
        var wsUri = new Uri(harness.WsBaseUrl);

        // 1. Version mismatch returns Reject(Protocol)
        using (var ws = new ClientWebSocket())
        {
            await ws.ConnectAsync(wsUri, CancellationToken.None);
            var conn = new WebSocketConnection(ws, new DnsEndPoint(wsUri.Host, wsUri.Port));
            byte[] helloFrame = CreateRawHelloFrame(
                (ushort)(ProtocolVersion.Value + 1),
                RulesVersion.Value,
                Content.ContentHash.ToArray(),
                "ABCDEF");
            await conn.SendAsync(helloFrame, CancellationToken.None);

            byte[] buffer = new byte[FrameCodec.MaxFrameBytes + FrameCodec.LengthPrefixBytes];
            FrameReadStatus status = await conn.ReadFrameAsync(buffer, CancellationToken.None);
            Assert.Equal(FrameReadStatus.Frame, status);
            int declared = (int)BinaryPrimitives.ReadUInt32LittleEndian(buffer);
            Assert.True(FrameCodec.TryReadFrame(buffer.AsSpan(0, FrameCodec.LengthPrefixBytes + declared), out byte frameType, out ReadOnlySpan<byte> payload));
            Assert.Equal(FrameTypes.Reject, frameType);
            Assert.True(HandshakeReader.TryReadReject(payload, out byte reason));
            Assert.Equal(RejectReasons.Protocol, reason);
            conn.Close("test-done");
        }

        // 2. Unknown room returns Reject(RoomNotFound)
        var joiner = new RoomJoinClient(new TcpTransport(), TimeProvider.System, Content.ContentHash);
        RoomJoinResult missing = await joiner.JoinAsync(
            CreateWsCandidate("ZZZZZZ", harness.WsBaseUrl),
            new RoomJoinRequest(Name: "P1", Role: HandshakeRoles.Player),
            CancellationToken.None);
        Assert.Equal(RoomJoinStatus.Rejected, missing.Status);
        Assert.Equal(RejectReasons.RoomNotFound, missing.RejectReason);
    }

    [Fact]
    public async Task WebSocket_DisconnectAndReconnect_ResumeSucceeds()
    {
        await using var harness = await WsServerHarness.StartAsync(
            new ServerHttpOptions(HttpPort: 0, TcpPort: 0));

        HttpResponseMessage createResp = await harness.Client.PostAsJsonAsync(
            "/rooms",
            new CreateRoomHttpRequest(Name: "ws-resume", MaxPlayers: 4),
            JsonOptions);
        CreateRoomHttpResponse? created = await createResp.Content.ReadFromJsonAsync<CreateRoomHttpResponse>(JsonOptions);
        Assert.NotNull(created?.WsUrl);

        var joiner = new RoomJoinClient(new TcpTransport(), TimeProvider.System, Content.ContentHash);
        RoomCandidate candidate = CreateWsCandidate(created.RoomCode, created.WsUrl);
        RoomJoinResult first = await joiner.JoinAsync(
            candidate,
            new RoomJoinRequest(Name: "P1", Role: HandshakeRoles.Player),
            CancellationToken.None);
        Assert.Equal(RoomJoinStatus.Joined, first.Status);
        Assert.NotNull(first.Welcome);
        Assert.NotNull(first.Connection);
        byte[] playerToken = first.Welcome.Value.PlayerToken;

        // 保持另一名真人在线，避免 D13 在全真人离线时立即销毁房间。
        RoomJoinResult second = await joiner.JoinAsync(
            candidate,
            new RoomJoinRequest(Name: "P2", Role: HandshakeRoles.Player),
            CancellationToken.None);
        Assert.Equal(RoomJoinStatus.Joined, second.Status);
        Assert.NotNull(second.Connection);
        await using IConnection p2Conn = second.Connection;

        HttpResponseMessage startResp = await harness.Client.PostAsJsonAsync(
            $"/rooms/{created.RoomCode}/start",
            new StartRoomHttpRequest(created.HostToken),
            JsonOptions);
        Assert.Equal(HttpStatusCode.OK, startResp.StatusCode);

        Assert.True(await WaitForFrameTypeAsync(first.Connection, FrameTypes.SyncBatch, TimeSpan.FromSeconds(5)));
        Assert.True(await WaitForFrameTypeAsync(p2Conn, FrameTypes.SyncBatch, TimeSpan.FromSeconds(5)));
        first.Connection.Close("simulated-drop");
        await first.Connection.DisposeAsync();

        // Allow host pump to observe disconnect and place seat into Grace.
        await Task.Delay(250);

        RoomJoinResult reconnected = await joiner.JoinAsync(
            candidate,
            new RoomJoinRequest(
                Name: "P1",
                Role: HandshakeRoles.Player,
                PlayerToken: playerToken),
            CancellationToken.None);
        Assert.Equal(RoomJoinStatus.Joined, reconnected.Status);
        Assert.NotNull(reconnected.Connection);
        await using IConnection resumedConn = reconnected.Connection;

        byte[] resumeFrame = new byte[FrameCodec.HeaderBytes + HandshakeCodec.ResumePayloadBytes];
        int written = HandshakeCodec.WriteResume(resumeFrame, new ResumeMessage(playerToken, 0));
        await resumedConn.SendAsync(resumeFrame.AsMemory(0, written), CancellationToken.None);

        Assert.True(await WaitForFrameTypeAsync(resumedConn, FrameTypes.SyncBatch, TimeSpan.FromSeconds(5)));
    }

    [Fact]
    public async Task WsUrl_Resolution_ForwardedProto_And_PublicWsUrl()
    {
        // A. X-Forwarded-Proto: https + PublicHost
        await using (var harness = await WsServerHarness.StartAsync(
            new ServerHttpOptions(HttpPort: 0, TcpPort: 0, PublicHost: "play.example.com")))
        {
            using var createReq = new HttpRequestMessage(HttpMethod.Post, "/rooms")
            {
                Content = JsonContent.Create(new CreateRoomHttpRequest(Name: "proxy"), options: JsonOptions),
            };
            createReq.Headers.TryAddWithoutValidation("X-Forwarded-Proto", "https, http");
            HttpResponseMessage createResp = await harness.Client.SendAsync(createReq);
            CreateRoomHttpResponse? created = await createResp.Content.ReadFromJsonAsync<CreateRoomHttpResponse>(JsonOptions);
            Assert.NotNull(created);
            Assert.Equal("wss://play.example.com/ws", created.WsUrl);

            using var detailReq = new HttpRequestMessage(HttpMethod.Get, $"/rooms/{created.RoomCode}");
            detailReq.Headers.TryAddWithoutValidation("X-Forwarded-Proto", "https");
            HttpResponseMessage detailResp = await harness.Client.SendAsync(detailReq);
            RoomDetailDto? detail = await detailResp.Content.ReadFromJsonAsync<RoomDetailDto>(JsonOptions);
            Assert.NotNull(detail);
            Assert.Equal("wss://play.example.com/ws", detail.WsUrl);

            using var joinReq = new HttpRequestMessage(HttpMethod.Post, $"/rooms/{created.RoomCode}/join")
            {
                Content = JsonContent.Create(new JoinRoomHttpRequest(Role: HandshakeRoles.Player), options: JsonOptions),
            };
            joinReq.Headers.TryAddWithoutValidation("X-Forwarded-Proto", "https");
            HttpResponseMessage joinResp = await harness.Client.SendAsync(joinReq);
            JoinRoomHttpResponse? joined = await joinResp.Content.ReadFromJsonAsync<JoinRoomHttpResponse>(JsonOptions);
            Assert.NotNull(joined);
            Assert.Equal("wss://play.example.com/ws", joined.WsUrl);
        }

        // B. Explicit PublicWsUrl overrides everything
        await using (var harness = await WsServerHarness.StartAsync(
            new ServerHttpOptions(HttpPort: 0, TcpPort: 0, PublicHost: "ignored.example.com", PublicWsUrl: "wss://custom.example.com:8443/ws")))
        {
            HttpResponseMessage createResp = await harness.Client.PostAsJsonAsync(
                "/rooms",
                new CreateRoomHttpRequest(Name: "explicit"),
                JsonOptions);
            CreateRoomHttpResponse? created = await createResp.Content.ReadFromJsonAsync<CreateRoomHttpResponse>(JsonOptions);
            Assert.NotNull(created);
            Assert.Equal("wss://custom.example.com:8443/ws", created.WsUrl);
        }
    }

    [Fact]
    public async Task GetWs_WithoutUpgrade_Returns400()
    {
        await using var harness = await WsServerHarness.StartAsync(
            new ServerHttpOptions(HttpPort: 0, TcpPort: 0));
        HttpResponseMessage resp = await harness.Client.GetAsync("/ws");
        Assert.Equal(HttpStatusCode.BadRequest, resp.StatusCode);
    }

    [Fact]
    public async Task DeleteRoom_CreatedUnjoined_ClosesAndRejectsBadToken()
    {
        await using var harness = await WsServerHarness.StartAsync(
            new ServerHttpOptions(HttpPort: 0, TcpPort: 0));

        HttpResponseMessage createResp = await harness.Client.PostAsJsonAsync(
            "/rooms",
            new CreateRoomHttpRequest(Name: "ghost", MaxPlayers: 4),
            JsonOptions);
        CreateRoomHttpResponse? created = await createResp.Content.ReadFromJsonAsync<CreateRoomHttpResponse>(JsonOptions);
        Assert.NotNull(created);

        // Wrong token -> 401
        HttpResponseMessage badToken = await harness.Client.DeleteAsync($"/rooms/{created.RoomCode}?hostToken=invalid");
        Assert.Equal(HttpStatusCode.Unauthorized, badToken.StatusCode);

        // Valid token -> 200 and room immediately removed
        HttpResponseMessage ok = await harness.Client.DeleteAsync($"/rooms/{created.RoomCode}?hostToken={Uri.EscapeDataString(created.HostToken)}");
        Assert.Equal(HttpStatusCode.OK, ok.StatusCode);

        HttpResponseMessage after = await harness.Client.GetAsync($"/rooms/{created.RoomCode}");
        Assert.Equal(HttpStatusCode.NotFound, after.StatusCode);
    }

    [Fact]
    public async Task Rfc6455ClientWebSocketConnection_EndToEnd_WithServerWsEndpoint()
    {
        await using var harness = await WsServerHarness.StartAsync(
            new ServerHttpOptions(HttpPort: 0, TcpPort: 0));

        HttpResponseMessage createResp = await harness.Client.PostAsJsonAsync(
            "/rooms",
            new CreateRoomHttpRequest(Name: "rfc6455", MaxPlayers: 4),
            JsonOptions);
        CreateRoomHttpResponse? created = await createResp.Content.ReadFromJsonAsync<CreateRoomHttpResponse>(JsonOptions);
        Assert.NotNull(created?.WsUrl);

        static async ValueTask<IConnection> ConnectRfc6455Async(Uri uri, TimeSpan timeout, CancellationToken ct)
        {
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
            deadline.CancelAfter(timeout);
            var tcp = new System.Net.Sockets.TcpClient();
            try
            {
                await tcp.ConnectAsync(uri.Host, uri.Port, deadline.Token);
                NetworkStream stream = tcp.GetStream();
                string hostHeader = uri.IsDefaultPort ? uri.Host : $"{uri.Host}:{uri.Port}";
                return await Rfc6455ClientWebSocketConnection.UpgradeAsync(
                    stream,
                    uri.PathAndQuery,
                    hostHeader,
                    new DnsEndPoint(uri.Host, uri.Port),
                    deadline.Token);
            }
            catch
            {
                tcp.Dispose();
                throw;
            }
        }

        var joiner = new RoomJoinClient(new TcpTransport(), TimeProvider.System, Content.ContentHash, ConnectRfc6455Async);
        RoomJoinResult joined = await joiner.JoinAsync(
            CreateWsCandidate(created.RoomCode, created.WsUrl),
            new RoomJoinRequest(Name: "Android", Role: HandshakeRoles.Player),
            CancellationToken.None);
        Assert.Equal(RoomJoinStatus.Joined, joined.Status);
        Assert.NotNull(joined.Connection);
        await using IConnection conn = joined.Connection;

        HttpResponseMessage startResp = await harness.Client.PostAsJsonAsync(
            $"/rooms/{created.RoomCode}/start",
            new StartRoomHttpRequest(created.HostToken),
            JsonOptions);
        Assert.Equal(HttpStatusCode.OK, startResp.StatusCode);

        Assert.True(await WaitForFrameTypeAsync(conn, FrameTypes.SyncBatch, TimeSpan.FromSeconds(5)));
    }

    [Fact]
    public async Task VoluntaryLeave_DuringMatch_ImmediatelyHandsOverToBot()
    {
        await using var harness = await WsServerHarness.StartAsync(
            new ServerHttpOptions(HttpPort: 0, TcpPort: 0));

        HttpResponseMessage createResp = await harness.Client.PostAsJsonAsync(
            "/rooms",
            new CreateRoomHttpRequest(Name: "leave-bot", MaxPlayers: 4),
            JsonOptions);
        CreateRoomHttpResponse? created = await createResp.Content.ReadFromJsonAsync<CreateRoomHttpResponse>(JsonOptions);
        Assert.NotNull(created?.WsUrl);

        var joiner = new RoomJoinClient(new TcpTransport(), TimeProvider.System, Content.ContentHash);
        RoomCandidate candidate = CreateWsCandidate(created.RoomCode, created.WsUrl);

        RoomJoinResult p1 = await joiner.JoinAsync(
            candidate,
            new RoomJoinRequest(Name: "P1", Role: HandshakeRoles.Player),
            CancellationToken.None);
        Assert.Equal(RoomJoinStatus.Joined, p1.Status);
        Assert.NotNull(p1.Welcome);
        Assert.NotNull(p1.Connection);
        await using IConnection p1Conn = p1.Connection;
        byte p1Seat = p1.Welcome.Value.SelfSeat;

        RoomJoinResult p2 = await joiner.JoinAsync(
            candidate,
            new RoomJoinRequest(Name: "P2", Role: HandshakeRoles.Player),
            CancellationToken.None);
        Assert.Equal(RoomJoinStatus.Joined, p2.Status);
        Assert.NotNull(p2.Welcome);
        Assert.NotNull(p2.Connection);
        await using IConnection p2Conn = p2.Connection;
        byte p2Seat = p2.Welcome.Value.SelfSeat;

        HttpResponseMessage startResp = await harness.Client.PostAsJsonAsync(
            $"/rooms/{created.RoomCode}/start",
            new StartRoomHttpRequest(created.HostToken),
            JsonOptions);
        Assert.Equal(HttpStatusCode.OK, startResp.StatusCode);

        Assert.True(await WaitForFrameTypeAsync(p1Conn, FrameTypes.SyncBatch, TimeSpan.FromSeconds(5)));
        Assert.True(await WaitForFrameTypeAsync(p2Conn, FrameTypes.SyncBatch, TimeSpan.FromSeconds(5)));

        // 模拟玩家明确点击退出（verb=7, slot=2）。
        byte[] leaveFrame = new byte[FrameCodec.HeaderBytes + 21];
        int written = FrameCodec.WriteCommand(
            leaveFrame,
            new CommandMessage(0, 1, LobbyVerbs.Ready, LobbyVerbs.ReadySlotVoluntaryLeave, 0));
        await p1Conn.SendAsync(leaveFrame.AsMemory(0, written), CancellationToken.None);

        ManagedRoom? room = harness.Rooms.Find(created.RoomCode);
        Assert.NotNull(room);
        GameSession? session = room.Host.ActiveSession;
        Assert.NotNull(session);

        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(2));
        while (session.GetSeatState(p1Seat) != SeatState.Bot && !deadline.IsCancellationRequested)
        {
            await Task.Delay(25);
        }

        Assert.Equal(SeatState.Bot, session.GetSeatState(p1Seat));
        Assert.Equal(SeatState.Online, session.GetSeatState(p2Seat));
        Assert.NotNull(harness.Rooms.Find(created.RoomCode));
    }

    [Fact]
    public async Task WebSocketConnection_ReadFrameAsync_FragmentedBinary_And_MalformedFrames()
    {
        // 1. Multi-chunk fragmented binary message
        byte[] payload = [1, 2, 3, 4, 5];
        byte[] validFrame = new byte[FrameCodec.HeaderBytes + payload.Length];
        int frameLen = FrameCodec.WriteHeader(validFrame, FrameTypes.Ping, payload.Length);
        payload.CopyTo(validFrame.AsSpan(frameLen));
        var fakeFrag = new ScriptedWebSocket(
            (validFrame[..3], WebSocketMessageType.Binary, false),
            (validFrame[3..7], WebSocketMessageType.Binary, false),
            (validFrame[7..], WebSocketMessageType.Binary, true));
        await using (var conn = new WebSocketConnection(fakeFrag, new IPEndPoint(IPAddress.Loopback, 12345)))
        {
            byte[] dest = new byte[FrameCodec.MaxFrameBytes + FrameCodec.LengthPrefixBytes];
            FrameReadStatus status = await conn.ReadFrameAsync(dest, CancellationToken.None);
            Assert.Equal(FrameReadStatus.Frame, status);
            Assert.True(dest.AsSpan(0, validFrame.Length).SequenceEqual(validFrame));
        }

        // 2. Text message -> Malformed
        var fakeText = new ScriptedWebSocket((Encoding.UTF8.GetBytes("hello"), WebSocketMessageType.Text, true));
        await using (var conn = new WebSocketConnection(fakeText, new IPEndPoint(IPAddress.Loopback, 12345)))
        {
            byte[] dest = new byte[FrameCodec.MaxFrameBytes + FrameCodec.LengthPrefixBytes];
            Assert.Equal(FrameReadStatus.Malformed, await conn.ReadFrameAsync(dest, CancellationToken.None));
        }

        // 3. Length mismatch -> Malformed
        byte[] badLen = new byte[FrameCodec.HeaderBytes + 2];
        BinaryPrimitives.WriteUInt32LittleEndian(badLen, 10);
        badLen[4] = FrameTypes.Ping;
        var fakeMismatch = new ScriptedWebSocket((badLen, WebSocketMessageType.Binary, true));
        await using (var conn = new WebSocketConnection(fakeMismatch, new IPEndPoint(IPAddress.Loopback, 12345)))
        {
            byte[] dest = new byte[FrameCodec.MaxFrameBytes + FrameCodec.LengthPrefixBytes];
            Assert.Equal(FrameReadStatus.Malformed, await conn.ReadFrameAsync(dest, CancellationToken.None));
        }

        // 4. Truncated (< 5 bytes) -> Malformed
        var fakeShort = new ScriptedWebSocket(([1, 2, 3], WebSocketMessageType.Binary, true));
        await using (var conn = new WebSocketConnection(fakeShort, new IPEndPoint(IPAddress.Loopback, 12345)))
        {
            byte[] dest = new byte[FrameCodec.MaxFrameBytes + FrameCodec.LengthPrefixBytes];
            Assert.Equal(FrameReadStatus.Malformed, await conn.ReadFrameAsync(dest, CancellationToken.None));
        }

        // 5. Close -> Closed
        var fakeClose = new ScriptedWebSocket(([], WebSocketMessageType.Close, true));
        await using (var conn = new WebSocketConnection(fakeClose, new IPEndPoint(IPAddress.Loopback, 12345)))
        {
            byte[] dest = new byte[FrameCodec.MaxFrameBytes + FrameCodec.LengthPrefixBytes];
            Assert.Equal(FrameReadStatus.Closed, await conn.ReadFrameAsync(dest, CancellationToken.None));
        }
    }

    private static RoomCandidate CreateWsCandidate(string roomCode, string wsUrl) =>
        new(
            new IPEndPoint(IPAddress.Loopback, 0),
            roomCode,
            roomCode,
            "Server",
            0,
            4,
            0,
            ProtocolVersion.Value,
            RulesVersion.Value,
            Content.ContentHash,
            10,
            false,
            false,
            true,
            string.Empty,
            0)
        {
            EndPoints = [],
            WebSocketUri = new Uri(wsUrl),
        };

    private static byte[] CreateRawHelloFrame(ushort protocolVersion, ushort rulesVersion, byte[] contentHash, string roomCode)
    {
        var hello = new HelloMessage(
            protocolVersion,
            rulesVersion,
            contentHash,
            new byte[HandshakeCodec.PlayerTokenBytes],
            HandshakeRoles.Player,
            roomCode,
            string.Empty,
            "BadVer",
            0,
            VoiceGenders.Female);
        int payloadBytes = HandshakeCodec.MinHelloPayloadBytes
            + Encoding.UTF8.GetByteCount(roomCode)
            + Encoding.UTF8.GetByteCount("BadVer");
        byte[] frame = new byte[FrameCodec.HeaderBytes + payloadBytes];
        int written = HandshakeCodec.WriteHello(frame, hello);
        return frame[..written];
    }

    private static async Task<bool> WaitForFrameTypeAsync(IConnection connection, byte targetFrameType, TimeSpan timeout)
    {
        using var cts = new CancellationTokenSource(timeout);
        byte[] buffer = new byte[FrameCodec.MaxFrameBytes + FrameCodec.LengthPrefixBytes];
        while (!cts.IsCancellationRequested)
        {
            FrameReadStatus status;
            try
            {
                status = await connection.ReadFrameAsync(buffer, cts.Token);
            }
            catch (OperationCanceledException)
            {
                return false;
            }

            if (status != FrameReadStatus.Frame)
            {
                return false;
            }

            int declared = (int)BinaryPrimitives.ReadUInt32LittleEndian(buffer);
            if (!FrameCodec.TryReadFrame(buffer.AsSpan(0, FrameCodec.LengthPrefixBytes + declared), out byte frameType, out _))
            {
                return false;
            }

            if (frameType == targetFrameType)
            {
                return true;
            }
        }

        return false;
    }

    private sealed class WsServerHarness : IAsyncDisposable
    {
        public required RoomManager Rooms { get; init; }

        public required MultiRoomTcpHost Host { get; init; }

        public required WebApplication App { get; init; }

        public required HttpClient Client { get; init; }

        public required string WsBaseUrl { get; init; }

        public static async Task<WsServerHarness> StartAsync(ServerHttpOptions options)
        {
            var rooms = new RoomManager(Content, Tables, new TestSessionFactory(), TimeProvider.System, _ => { });
            var host = new MultiRoomTcpHost(rooms, TimeProvider.System, _ => { });
            host.StartWithoutTcp();

            var app = ServerWebApp.Build(
                rooms,
                () => host.Port,
                EmptyReplayCatalog.Instance,
                new ReplayTokenService(TimeProvider.System),
                TimeProvider.System,
                options,
                acceptWebSocketConnection: host.AcceptExternalConnection);
            await app.StartAsync();

            IServerAddressesFeature? addresses = app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>();
            string baseAddress = addresses!.Addresses.First().Replace("0.0.0.0", "127.0.0.1").Replace("[::]", "127.0.0.1");
            var client = new HttpClient { BaseAddress = new Uri(baseAddress) };
            string wsBase = baseAddress.Replace("http://", "ws://", StringComparison.OrdinalIgnoreCase).TrimEnd('/') + "/ws";

            return new WsServerHarness
            {
                Rooms = rooms,
                Host = host,
                App = app,
                Client = client,
                WsBaseUrl = wsBase,
            };
        }

        public async ValueTask DisposeAsync()
        {
            Client.Dispose();
            await App.StopAsync();
            await App.DisposeAsync();
            await Host.DisposeAsync();
            Rooms.Dispose();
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

    private sealed class ScriptedWebSocket(params (byte[] Data, WebSocketMessageType Type, bool EndOfMessage)[] chunks) : WebSocket
    {
        private readonly Queue<(byte[] Data, WebSocketMessageType Type, bool EndOfMessage)> _chunks = new(chunks);
        private WebSocketState _state = WebSocketState.Open;

        public override WebSocketCloseStatus? CloseStatus => null;

        public override string? CloseStatusDescription => null;

        public override WebSocketState State => _state;

        public override string? SubProtocol => null;

        public override void Abort() => _state = WebSocketState.Aborted;

        public override Task CloseAsync(WebSocketCloseStatus closeStatus, string? statusDescription, CancellationToken cancellationToken)
        {
            _state = WebSocketState.Closed;
            return Task.CompletedTask;
        }

        public override Task CloseOutputAsync(WebSocketCloseStatus closeStatus, string? statusDescription, CancellationToken cancellationToken)
        {
            _state = WebSocketState.CloseSent;
            return Task.CompletedTask;
        }

        public override void Dispose() => _state = WebSocketState.Closed;

        public override Task<WebSocketReceiveResult> ReceiveAsync(ArraySegment<byte> buffer, CancellationToken cancellationToken) =>
            throw new NotSupportedException();

        public override ValueTask<ValueWebSocketReceiveResult> ReceiveAsync(Memory<byte> buffer, CancellationToken cancellationToken)
        {
            if (_chunks.Count == 0)
            {
                return ValueTask.FromResult(new ValueWebSocketReceiveResult(0, WebSocketMessageType.Close, true));
            }

            var (data, type, endOfMessage) = _chunks.Dequeue();
            data.CopyTo(buffer);
            return ValueTask.FromResult(new ValueWebSocketReceiveResult(data.Length, type, endOfMessage));
        }

        public override Task SendAsync(ArraySegment<byte> buffer, WebSocketMessageType messageType, bool endOfMessage, CancellationToken cancellationToken) =>
            Task.CompletedTask;
    }
}
