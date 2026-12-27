using System.Buffers.Binary;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.Extensions.DependencyInjection;
using Mahjong.Core.Content;
using Mahjong.Core.Content.Tables;
using Mahjong.Core.Protocol;
using Mahjong.Core.Rules;
using Mahjong.Server.Http;
using Mahjong.Session;
using Mahjong.Session.Network;
using Mahjong.Session.Sync;
using Mahjong.Tests.Support;
using Xunit;

namespace Mahjong.Tests.Server;

public sealed class ServerHttpApiTests
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    private static readonly Lazy<ContentCatalog> ContentHolder =
        new(static () => ContentCatalog.Load(RepoPaths.ContentDirectory));

    private static readonly Lazy<TableCatalog> TablesHolder =
        new(static () => TableCatalog.Load(RepoPaths.TablesDirectory));

    private static ContentCatalog Content => ContentHolder.Value;

    private static TableCatalog Tables => TablesHolder.Value;

    [Fact]
    public async Task Healthz_And_RoomLifecycle_FullHttpAndTcpFlow()
    {
        await using var harness = await TestServerHarness.StartAsync(
            new ServerHttpOptions(HttpPort: 0, TcpPort: 0, PublicHost: "play.example.com", PublicTcpPort: 9123));

        // 1. /healthz
        HealthzHttpResponse? health = await harness.Client.GetFromJsonAsync<HealthzHttpResponse>("/healthz", JsonOptions);
        Assert.NotNull(health);
        Assert.True(health.Ok);
        Assert.Equal(0, health.Rooms);
        Assert.Equal("0.5.10", health.Version);
        Assert.Equal($"p{ProtocolVersion.Value}-r{RulesVersion.Value}", health.Protocol);

        // 2. POST /rooms 带自定义 D29 规则与密码
        var createReq = new CreateRoomHttpRequest(
            Name: "测试房",
            Password: "secret",
            MaxPlayers: 4,
            Rules: new MatchRulesDto("FlipIndicator", null, "NoHonors108", 16, 6));
        HttpResponseMessage createResp = await harness.Client.PostAsJsonAsync("/rooms", createReq, JsonOptions);
        Assert.Equal(HttpStatusCode.OK, createResp.StatusCode);
        CreateRoomHttpResponse? created = await createResp.Content.ReadFromJsonAsync<CreateRoomHttpResponse>(JsonOptions);
        Assert.NotNull(created);
        Assert.Equal("play.example.com", created.Host);
        Assert.Equal(9123, created.Port);
        Assert.Equal(ProtocolVersion.Value, created.ProtocolVersion);
        Assert.Equal(RulesVersion.Value, created.RulesVersion);
        Assert.Equal("FlipIndicator", created.Rules.JokerMode);
        Assert.Equal("NoHonors108", created.Rules.TilePool);
        Assert.Equal(16, created.Rules.TotalRounds);
        Assert.Equal(6, created.Rules.HorseCount);
        Assert.False(string.IsNullOrWhiteSpace(created.HostToken));

        // 3. GET /rooms & GET /rooms/{code}
        RoomListItemDto[]? list = await harness.Client.GetFromJsonAsync<RoomListItemDto[]>("/rooms?state=created", JsonOptions);
        Assert.NotNull(list);
        RoomListItemDto item = Assert.Single(list);
        Assert.Equal(created.RoomCode, item.RoomCode);
        Assert.True(item.HasPassword);
        Assert.Equal("测试房", item.Name);

        RoomDetailDto? detail = await harness.Client.GetFromJsonAsync<RoomDetailDto>($"/rooms/{created.RoomCode.ToLowerInvariant()}", JsonOptions);
        Assert.NotNull(detail);
        Assert.Equal("play.example.com", detail.Host);
        Assert.Equal(9123, detail.Port);
        Assert.Equal("created", detail.State);

        // 4. POST /rooms/{code}/join 错误密码 401，正确密码 200
        HttpResponseMessage badPw = await harness.Client.PostAsJsonAsync($"/rooms/{created.RoomCode}/join", new JoinRoomHttpRequest("wrong", 0), JsonOptions);
        Assert.Equal(HttpStatusCode.Unauthorized, badPw.StatusCode);

        HttpResponseMessage goodJoin = await harness.Client.PostAsJsonAsync($"/rooms/{created.RoomCode}/join", new JoinRoomHttpRequest("secret", 0), JsonOptions);
        Assert.Equal(HttpStatusCode.OK, goodJoin.StatusCode);
        JoinRoomHttpResponse? joinData = await goodJoin.Content.ReadFromJsonAsync<JoinRoomHttpResponse>(JsonOptions);
        Assert.NotNull(joinData);
        Assert.Equal("play.example.com", joinData.Host);
        Assert.Equal(9123, joinData.Port);

        // 5. 0 人开局 409；错误 hostToken 401
        HttpResponseMessage unauthStart = await harness.Client.PostAsJsonAsync($"/rooms/{created.RoomCode}/start", new StartRoomHttpRequest("bad-token"), JsonOptions);
        Assert.Equal(HttpStatusCode.Unauthorized, unauthStart.StatusCode);

        HttpResponseMessage emptyStart = await harness.Client.PostAsJsonAsync($"/rooms/{created.RoomCode}/start", new StartRoomHttpRequest(created.HostToken), JsonOptions);
        Assert.Equal(HttpStatusCode.Conflict, emptyStart.StatusCode);

        // 6. 真实 TCP 入座后通过 HTTP start 开局
        using var tcp = new TcpClient();
        await tcp.ConnectAsync("127.0.0.1", harness.TcpPort);
        byte[] helloPayload = BuildHelloPayload(created.RoomCode, "secret");
        await SendFrameAsync(tcp, FrameTypes.Hello, helloPayload);
        byte frameType = await ReadFrameTypeAsync(tcp);
        Assert.Equal(FrameTypes.Welcome, frameType);

        WaitUntil(() => harness.Rooms.Find(created.RoomCode)?.Host.ConnectedHumanCount == 1);
        HttpResponseMessage okStart = await harness.Client.PostAsJsonAsync($"/rooms/{created.RoomCode}/start", new StartRoomHttpRequest(created.HostToken), JsonOptions);
        Assert.Equal(HttpStatusCode.OK, okStart.StatusCode);
        StartRoomHttpResponse? started = await okStart.Content.ReadFromJsonAsync<StartRoomHttpResponse>(JsonOptions);
        Assert.True(started?.Started);
    }

    [Fact]
    public async Task ErrorCodes_400_404_429_And_BodyLimit8KB()
    {
        await using var harness = await TestServerHarness.StartAsync(
            new ServerHttpOptions(HttpPort: 0, TcpPort: 0, MaxBodyBytes: 8192, CreateRoomRateLimitSeconds: 1));

        // 1. 第一次建房成功，1 秒内第二次 429，推进时钟后恢复 200
        HttpResponseMessage first = await harness.Client.PostAsJsonAsync("/rooms", new CreateRoomHttpRequest("A"), JsonOptions);
        Assert.Equal(HttpStatusCode.OK, first.StatusCode);
        CreateRoomHttpResponse? created = await first.Content.ReadFromJsonAsync<CreateRoomHttpResponse>(JsonOptions);
        Assert.NotNull(created);
        Assert.Equal(harness.TcpPort, created.Port);

        HttpResponseMessage limited = await harness.Client.PostAsJsonAsync("/rooms", new CreateRoomHttpRequest("B"), JsonOptions);
        Assert.Equal(HttpStatusCode.TooManyRequests, limited.StatusCode);

        harness.Clock.Advance(TimeSpan.FromSeconds(1));
        HttpResponseMessage afterWait = await harness.Client.PostAsJsonAsync("/rooms", new CreateRoomHttpRequest("C"), JsonOptions);
        Assert.Equal(HttpStatusCode.OK, afterWait.StatusCode);

        // 2. 请求体 > 8KB 返回 400
        harness.Clock.Advance(TimeSpan.FromSeconds(1));
        string huge = new('a', 9000);
        using var hugeContent = new StringContent($"{{\"name\":\"{huge}\"}}", Encoding.UTF8, "application/json");
        HttpResponseMessage tooLarge = await harness.Client.PostAsync("/rooms", hugeContent);
        Assert.Equal(HttpStatusCode.BadRequest, tooLarge.StatusCode);

        // 3. 非法参数 400
        HttpResponseMessage badState = await harness.Client.GetAsync("/rooms?state=bogus");
        Assert.Equal(HttpStatusCode.BadRequest, badState.StatusCode);

        HttpResponseMessage badRole = await harness.Client.PostAsJsonAsync($"/rooms/{created.RoomCode}/join", new JoinRoomHttpRequest(null, 9), JsonOptions);
        Assert.Equal(HttpStatusCode.BadRequest, badRole.StatusCode);

        harness.Clock.Advance(TimeSpan.FromSeconds(1));
        HttpResponseMessage badRule = await harness.Client.PostAsJsonAsync(
            "/rooms",
            new CreateRoomHttpRequest("Bad", Rules: new MatchRulesDto("FixedType", 99, "Standard136", 8, 4)),
            JsonOptions);
        Assert.Equal(HttpStatusCode.BadRequest, badRule.StatusCode);

        harness.Clock.Advance(TimeSpan.FromSeconds(1));
        HttpResponseMessage badDifficulty = await harness.Client.PostAsJsonAsync(
            "/rooms",
            new CreateRoomHttpRequest("BadDiff", Rules: new MatchRulesDto("FixedType", 31, "Standard136", 8, 4, "Impossible")),
            JsonOptions);
        Assert.Equal(HttpStatusCode.BadRequest, badDifficulty.StatusCode);

        harness.Clock.Advance(TimeSpan.FromSeconds(1));
        HttpResponseMessage hardRoomResp = await harness.Client.PostAsJsonAsync(
            "/rooms",
            new CreateRoomHttpRequest("HardRoom", Rules: new MatchRulesDto("FixedType", 31, "Standard136", 8, 4, "Hard")),
            JsonOptions);
        Assert.Equal(HttpStatusCode.OK, hardRoomResp.StatusCode);
        CreateRoomHttpResponse? hardRoom = await hardRoomResp.Content.ReadFromJsonAsync<CreateRoomHttpResponse>(JsonOptions);
        Assert.NotNull(hardRoom);
        Assert.Equal("Hard", hardRoom.Rules.BotDifficulty);

        RoomDetailDto? hardDetail = await harness.Client.GetFromJsonAsync<RoomDetailDto>($"/rooms/{hardRoom.RoomCode}", JsonOptions);
        Assert.NotNull(hardDetail);
        Assert.Equal("Hard", hardDetail.Rules.BotDifficulty);

        harness.Clock.Advance(TimeSpan.FromSeconds(1));
        HttpResponseMessage defaultDiffResp = await harness.Client.PostAsJsonAsync(
            "/rooms",
            new CreateRoomHttpRequest("DefaultDiff", Rules: new MatchRulesDto("FixedType", 31, "Standard136", 8, 4)),
            JsonOptions);
        Assert.Equal(HttpStatusCode.OK, defaultDiffResp.StatusCode);
        CreateRoomHttpResponse? defaultDiffRoom = await defaultDiffResp.Content.ReadFromJsonAsync<CreateRoomHttpResponse>(JsonOptions);
        Assert.NotNull(defaultDiffRoom);
        Assert.Equal("Normal", defaultDiffRoom.Rules.BotDifficulty);

        HttpResponseMessage badLimit = await harness.Client.GetAsync("/replays?limit=0");
        Assert.Equal(HttpStatusCode.BadRequest, badLimit.StatusCode);

        // 4. 不存在资源 404
        Assert.Equal(HttpStatusCode.NotFound, (await harness.Client.GetAsync("/rooms/NOPE99")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await harness.Client.PostAsJsonAsync("/rooms/NOPE99/join", new JoinRoomHttpRequest(), JsonOptions)).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await harness.Client.PostAsJsonAsync("/rooms/NOPE99/start", new StartRoomHttpRequest("x"), JsonOptions)).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await harness.Client.PostAsync("/replays/missing/token", null)).StatusCode);
    }

    [Fact]
    public async Task Replays_ListFilter_TokenOnce_Expiry_And_Range206()
    {
        byte[] sample1 = Enumerable.Range(0, 128).Select(i => (byte)i).ToArray();
        byte[] sample2 = Enumerable.Range(0, 64).Select(i => (byte)(255 - i)).ToArray();
        var catalog = new InMemoryReplayCatalog(
        [
            (new ServerReplayEntry("r1", new DateTimeOffset(2026, 12, 25, 1, 0, 0, TimeSpan.Zero), "ROOM22", ["A", "B", "C", "D"], sample1.Length, true), sample1),
            (new ServerReplayEntry("r2", new DateTimeOffset(2026, 12, 25, 2, 0, 0, TimeSpan.Zero), "ROOM33", ["E", "F", "G", "H"], sample2.Length, false), sample2),
        ]);

        await using var harness = await TestServerHarness.StartAsync(
            new ServerHttpOptions(HttpPort: 0, TcpPort: 0),
            catalog);

        // 列表与 roomCode 过滤
        ReplayListItemDto[]? all = await harness.Client.GetFromJsonAsync<ReplayListItemDto[]>("/replays?limit=30", JsonOptions);
        Assert.NotNull(all);
        Assert.Equal(2, all.Length);
        Assert.Equal("r2", all[0].Id);

        ReplayListItemDto[]? filtered = await harness.Client.GetFromJsonAsync<ReplayListItemDto[]>("/replays?roomCode=room22", JsonOptions);
        Assert.NotNull(filtered);
        Assert.Equal("r1", Assert.Single(filtered).Id);

        // 申请 token 并执行二次 Range 206 续传
        HttpResponseMessage tokenResp = await harness.Client.PostAsync("/replays/r1/token", null);
        Assert.Equal(HttpStatusCode.OK, tokenResp.StatusCode);
        ReplayTokenHttpResponse? token = await tokenResp.Content.ReadFromJsonAsync<ReplayTokenHttpResponse>(JsonOptions);
        Assert.NotNull(token);

        using var rangeReq1 = new HttpRequestMessage(HttpMethod.Get, token.Url);
        rangeReq1.Headers.Range = new RangeHeaderValue(0, 15);
        HttpResponseMessage rangeResp1 = await harness.Client.SendAsync(rangeReq1);
        Assert.Equal(HttpStatusCode.PartialContent, rangeResp1.StatusCode);
        Assert.Equal(sample1[..16], await rangeResp1.Content.ReadAsByteArrayAsync());
        Assert.Equal(0, rangeResp1.Content.Headers.ContentRange?.From);
        Assert.Equal(15, rangeResp1.Content.Headers.ContentRange?.To);
        Assert.Equal(sample1.Length, rangeResp1.Content.Headers.ContentRange?.Length);

        // Range token 在有效期内可继续续传，含开放式断点续传（bytes=32-）
        using var rangeReq2 = new HttpRequestMessage(HttpMethod.Get, token.Url);
        rangeReq2.Headers.Range = new RangeHeaderValue(16, 31);
        HttpResponseMessage rangeResp2 = await harness.Client.SendAsync(rangeReq2);
        Assert.Equal(HttpStatusCode.PartialContent, rangeResp2.StatusCode);
        Assert.Equal(sample1[16..32], await rangeResp2.Content.ReadAsByteArrayAsync());

        using var resumeReq = new HttpRequestMessage(HttpMethod.Get, token.Url);
        resumeReq.Headers.Range = new RangeHeaderValue(32, null);
        HttpResponseMessage resumeResp = await harness.Client.SendAsync(resumeReq);
        Assert.Equal(HttpStatusCode.PartialContent, resumeResp.StatusCode);
        Assert.Equal(sample1[32..], await resumeResp.Content.ReadAsByteArrayAsync());

        // 全量下载一次性消费 token，二次复用返回 401
        HttpResponseMessage fullResp = await harness.Client.GetAsync(token.Url);
        Assert.Equal(HttpStatusCode.OK, fullResp.StatusCode);
        Assert.Equal(sample1, await fullResp.Content.ReadAsByteArrayAsync());

        HttpResponseMessage reused = await harness.Client.GetAsync(token.Url);
        Assert.Equal(HttpStatusCode.Unauthorized, reused.StatusCode);

        // 过期 token 返回 401
        ReplayTokenHttpResponse? expiring = await (await harness.Client.PostAsync("/replays/r2/token", null))
            .Content.ReadFromJsonAsync<ReplayTokenHttpResponse>(JsonOptions);
        Assert.NotNull(expiring);
        harness.Clock.Advance(TimeSpan.FromMinutes(10));
        HttpResponseMessage expired = await harness.Client.GetAsync(expiring.Url);
        Assert.Equal(HttpStatusCode.Unauthorized, expired.StatusCode);

        // 无效 token 返回 401
        HttpResponseMessage invalid = await harness.Client.GetAsync("/replays/r1?token=not-valid");
        Assert.Equal(HttpStatusCode.Unauthorized, invalid.StatusCode);
    }

    private static byte[] BuildHelloPayload(string roomCode, string password)
    {
        var hello = new HelloMessage(
            ProtocolVersion.Value,
            RulesVersion.Value,
            Content.ContentHash.ToArray(),
            new byte[HandshakeCodec.PlayerTokenBytes],
            HandshakeRoles.Player,
            roomCode,
            password,
            "HttpTester",
            1,
            VoiceGenders.Female);
        byte[] frame = new byte[FrameCodec.MaxFrameBytes];
        int written = HandshakeCodec.WriteHello(frame, hello);
        return frame[FrameCodec.HeaderBytes..written];
    }

    private static async Task SendFrameAsync(TcpClient client, byte frameType, byte[] payload)
    {
        byte[] frame = new byte[FrameCodec.HeaderBytes + payload.Length];
        BinaryPrimitives.WriteUInt32LittleEndian(frame, (uint)(1 + payload.Length));
        frame[4] = frameType;
        payload.CopyTo(frame.AsSpan(FrameCodec.HeaderBytes));
        await client.GetStream().WriteAsync(frame);
    }

    private static async Task<byte> ReadFrameTypeAsync(TcpClient client)
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        NetworkStream stream = client.GetStream();
        byte[] header = new byte[4];
        await ReadExactAsync(stream, header, cts.Token);
        uint length = BinaryPrimitives.ReadUInt32LittleEndian(header);
        byte[] body = new byte[length];
        await ReadExactAsync(stream, body, cts.Token);
        return body[0];
    }

    private static async Task ReadExactAsync(NetworkStream stream, byte[] buffer, CancellationToken token)
    {
        int offset = 0;
        while (offset < buffer.Length)
        {
            int read = await stream.ReadAsync(buffer.AsMemory(offset), token);
            Assert.True(read > 0);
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
                throw new TimeoutException("Condition timed out.");
            }

            Thread.Sleep(10);
        }
    }

    private sealed class TestServerHarness : IAsyncDisposable
    {
        public required FakeClock Clock { get; init; }

        public required RoomManager Rooms { get; init; }

        public required MultiRoomTcpHost TcpHost { get; init; }

        public required WebApplication App { get; init; }

        public required HttpClient Client { get; init; }

        public int TcpPort => TcpHost.Port;

        public static async Task<TestServerHarness> StartAsync(
            ServerHttpOptions options,
            IReplayCatalog? replays = null)
        {
            var clock = new FakeClock();
            var rooms = new RoomManager(Content, Tables, new TestSessionFactory(), clock, _ => { });
            var tcpHost = new MultiRoomTcpHost(rooms, TimeProvider.System, _ => { });
            tcpHost.Bind(0);
            tcpHost.Start();

            var app = ServerWebApp.Build(
                rooms,
                () => tcpHost.Port,
                replays ?? EmptyReplayCatalog.Instance,
                new ReplayTokenService(clock),
                clock,
                options);
            await app.StartAsync();

            IServerAddressesFeature? addresses = app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>();
            string baseAddress = addresses!.Addresses.First().Replace("0.0.0.0", "127.0.0.1").Replace("[::]", "127.0.0.1");
            var client = new HttpClient { BaseAddress = new Uri(baseAddress) };

            return new TestServerHarness
            {
                Clock = clock,
                Rooms = rooms,
                TcpHost = tcpHost,
                App = app,
                Client = client,
            };
        }

        public async ValueTask DisposeAsync()
        {
            Client.Dispose();
            await App.StopAsync();
            await App.DisposeAsync();
            await TcpHost.DisposeAsync();
            Rooms.Dispose();
        }
    }

    private sealed class InMemoryReplayCatalog(IEnumerable<(ServerReplayEntry Entry, byte[] Bytes)> items) : IReplayCatalog
    {
        private readonly List<(ServerReplayEntry Entry, byte[] Bytes)> _items = [.. items];

        public IReadOnlyList<ServerReplayEntry> List(int limit, string? roomCode = null) =>
            _items
                .Where(x => string.IsNullOrEmpty(roomCode) || string.Equals(x.Entry.RoomCode, roomCode, StringComparison.OrdinalIgnoreCase))
                .OrderByDescending(x => x.Entry.CreatedAtUtc)
                .Take(limit)
                .Select(x => x.Entry)
                .ToArray();

        public bool TryGet(string id, out ServerReplayEntry entry)
        {
            var found = _items.FirstOrDefault(x => string.Equals(x.Entry.Id, id, StringComparison.Ordinal));
            if (found.Entry is null)
            {
                entry = default!;
                return false;
            }

            entry = found.Entry;
            return true;
        }

        public ReplayOpenStatus OpenRead(string id, out Stream? stream, out ServerReplayEntry entry)
        {
            var found = _items.FirstOrDefault(x => string.Equals(x.Entry.Id, id, StringComparison.Ordinal));
            if (found.Entry is null)
            {
                stream = null;
                entry = default!;
                return ReplayOpenStatus.NotFound;
            }

            entry = found.Entry;
            stream = new MemoryStream(found.Bytes, writable: false);
            return ReplayOpenStatus.Found;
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
        private DateTimeOffset _utcNow = new(2026, 12, 25, 12, 0, 0, TimeSpan.Zero);

        public override long TimestampFrequency => TimeSpan.TicksPerSecond;

        public override long GetTimestamp() => Interlocked.Read(ref _timestamp);

        public override DateTimeOffset GetUtcNow() => _utcNow;

        public void Advance(TimeSpan delta)
        {
            Interlocked.Add(ref _timestamp, delta.Ticks);
            _utcNow += delta;
        }
    }
}
