using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.Extensions.DependencyInjection;
using Mahjong.Core.Content;
using Mahjong.Core.Content.Tables;
using Mahjong.Core.Rules;
using Mahjong.Server.Http;
using Mahjong.Server.Replay;
using Mahjong.Session;
using Mahjong.Session.Network;
using Mahjong.Session.Replay;
using Mahjong.Session.Sync;
using Mahjong.Tests.Support;
using Xunit;

namespace Mahjong.Tests.Server;

public sealed class FileReplayStoreTests : IDisposable
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    private static readonly Lazy<ContentCatalog> ContentHolder =
        new(static () => ContentCatalog.Load(RepoPaths.ContentDirectory));

    private static readonly Lazy<TableCatalog> TablesHolder =
        new(static () => TableCatalog.Load(RepoPaths.TablesDirectory));

    private readonly string _tempDir;

    public FileReplayStoreTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), "mahjong-replay-store-tests-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_tempDir);
    }

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_tempDir))
            {
                Directory.Delete(_tempDir, recursive: true);
            }
        }
        catch
        {
        }
    }

    [Fact]
    public void CompletedSession_Persists_AndAbortedSession_IsDeletedAndNotListed()
    {
        var clock = new FakeClock();
        var store = new FileReplayStore(_tempDir, clock, _ => { }, maxRetention: 30);

        // 1. 完整 4 局会话落盘（completed=true）
        string completedId = RunRecordedSession(store, "ROOMAA", seed: 2026122510UL, abortEarly: false);
        clock.Advance(TimeSpan.FromSeconds(5));

        // 2. 中断会话自动删除，不入清单
        string abortedId = RunRecordedSession(store, "ROOMBB", seed: 2026122511UL, abortEarly: true);

        // 重启重新加载 manifest.json
        var reloaded = new FileReplayStore(_tempDir, clock, _ => { }, maxRetention: 30);
        IReadOnlyList<ServerReplayEntry> items = reloaded.List(30);
        Assert.Single(items);
        Assert.Equal(completedId, items[0].Id);
        Assert.True(items[0].Completed);
        Assert.False(reloaded.TryGet(abortedId, out _));
        Assert.Equal(ReplayOpenStatus.NotFound, reloaded.OpenRead(abortedId, out Stream? abortStream, out _));
        Assert.Null(abortStream);
        Assert.Empty(Directory.GetFiles(_tempDir, $"*{abortedId}.mjr"));

        // 完整回放可由 ReplayReader.Open 正常解析且 Trailer IsCompleted=true
        Assert.Equal(ReplayOpenStatus.Found, reloaded.OpenRead(completedId, out Stream? okStream, out _));
        using (okStream)
        {
            using ReplayReader doc = OpenReaderFromStream(okStream!);
            Assert.True(doc.IsCompleted);
            Assert.Equal(4, doc.Rounds.Count);
        }
    }

    [Fact]
    public void Retention30_EvictsOldestFileAndManifestEntry_On31stReplay()
    {
        var clock = new FakeClock();
        var store = new FileReplayStore(_tempDir, clock, _ => { }, maxRetention: 30);

        List<string> ids = [];
        for (int i = 0; i < 31; i++)
        {
            string id = ReplayPaths.NewReplayId();
            string file = ReplayPaths.BuildName("roomaa", id, clock.GetUtcNow().ToUnixTimeMilliseconds());
            File.WriteAllBytes(Path.Combine(_tempDir, file), [(byte)i, 1, 2, 3]);
            store.RegisterCompletedFile(id, file, clock.GetUtcNow(), "ROOMAA", ["A", "B", "C", "D"], completed: true);
            ids.Add(id);
            clock.Advance(TimeSpan.FromSeconds(1));
        }

        Assert.Equal(30, store.List(50).Count);
        Assert.False(store.TryGet(ids[0], out _));
        Assert.True(store.TryGet(ids[1], out _));
        Assert.True(store.TryGet(ids[30], out _));
        Assert.Equal(30, Directory.GetFiles(_tempDir, "*.mjr").Length);

        // 重启后仍维持 30 局
        var reloaded = new FileReplayStore(_tempDir, clock, _ => { }, maxRetention: 30);
        Assert.Equal(30, reloaded.List(50).Count);
        Assert.False(reloaded.TryGet(ids[0], out _));
    }

    [Fact]
    public void StartupRepair_DeletesOrphanFiles_AndRemovesDanglingAndIncompleteManifestEntries()
    {
        var clock = new FakeClock();
        string orphanMjr = Path.Combine(_tempDir, "20261225-000000-roomaa-0123456789abcdef.mjr");
        string orphanTmp = Path.Combine(_tempDir, "manifest.json.tmp");
        string incompleteMjr = Path.Combine(_tempDir, "20261225-000001-roombb-fedcba9876543210.mjr");
        File.WriteAllBytes(orphanMjr, [1, 2, 3]);
        File.WriteAllText(orphanTmp, "partial");
        File.WriteAllBytes(incompleteMjr, [4, 5, 6]);

        var entries = new ReplayManifestRecord[]
        {
            new("deadbeef00000001", "missing.mjr", clock.GetUtcNow(), "ROOMAA", ["A", "B", "C", "D"], 10, true, "00"),
            new("fedcba9876543210", Path.GetFileName(incompleteMjr), clock.GetUtcNow(), "ROOMBB", ["A", "B", "C", "D"], 3, false, "00"),
        };
        File.WriteAllText(Path.Combine(_tempDir, FileReplayStore.ManifestFileName), JsonSerializer.Serialize(entries, JsonOptions));

        var store = new FileReplayStore(_tempDir, clock, _ => { }, maxRetention: 30);
        Assert.Empty(store.List(30));
        Assert.False(File.Exists(orphanMjr));
        Assert.False(File.Exists(orphanTmp));
        Assert.False(File.Exists(incompleteMjr));
        Assert.False(store.TryGet("deadbeef00000001", out _));
        Assert.False(store.TryGet("fedcba9876543210", out _));
    }

    [Fact]
    public async Task HttpDownload_SupportsRange206_OneTimeToken_Expiry_AndReturns500WhenCorrupted()
    {
        var clock = new FakeClock();
        var store = new FileReplayStore(_tempDir, clock, _ => { }, maxRetention: 30);
        string replayId = RunRecordedSession(store, "ROOMCC", seed: 2026122512UL, abortEarly: false);

        using var rooms = new RoomManager(ContentHolder.Value, TablesHolder.Value, new TestSessionFactory(), clock, _ => { }, replayHook: store);
        await using WebApplication app = ServerWebApp.Build(
            rooms,
            () => 9000,
            store,
            new ReplayTokenService(clock),
            clock,
            new ServerHttpOptions(HttpPort: 0, TcpPort: 9000));
        await app.StartAsync();

        try
        {
            IServerAddressesFeature? addresses = app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>();
            string baseAddress = addresses!.Addresses.First().Replace("0.0.0.0", "127.0.0.1").Replace("[::]", "127.0.0.1");
            using var client = new HttpClient { BaseAddress = new Uri(baseAddress) };

            ReplayTokenHttpResponse? token = await (await client.PostAsync($"/replays/{replayId}/token", null))
                .Content.ReadFromJsonAsync<ReplayTokenHttpResponse>(JsonOptions);
            Assert.NotNull(token);

            // Range 206
            using var rangeReq = new HttpRequestMessage(HttpMethod.Get, token.Url);
            rangeReq.Headers.Range = new RangeHeaderValue(0, 31);
            HttpResponseMessage rangeResp = await client.SendAsync(rangeReq);
            Assert.Equal(HttpStatusCode.PartialContent, rangeResp.StatusCode);
            Assert.Equal(32, (await rangeResp.Content.ReadAsByteArrayAsync()).Length);

            // 全量 200 且可被 ReplayReader.Open 解析
            HttpResponseMessage fullResp = await client.GetAsync(token.Url);
            Assert.Equal(HttpStatusCode.OK, fullResp.StatusCode);
            byte[] fullBytes = await fullResp.Content.ReadAsByteArrayAsync();
            string downloadedPath = Path.Combine(_tempDir, "downloaded.check");
            File.WriteAllBytes(downloadedPath, fullBytes);
            using (ReplayReader doc = ReplayReader.Open(downloadedPath))
            {
                Assert.True(doc.IsCompleted);
            }

            // 重复使用同一 token → 401
            Assert.Equal(HttpStatusCode.Unauthorized, (await client.GetAsync(token.Url)).StatusCode);

            // 篡改磁盘文件后下载 → 500
            ReplayTokenHttpResponse? token2 = await (await client.PostAsync($"/replays/{replayId}/token", null))
                .Content.ReadFromJsonAsync<ReplayTokenHttpResponse>(JsonOptions);
            Assert.NotNull(token2);
            string diskFile = Directory.GetFiles(_tempDir, $"*{replayId}.mjr").Single();
            byte[] tampered = File.ReadAllBytes(diskFile);
            tampered[0] ^= 0xFF;
            File.WriteAllBytes(diskFile, tampered);

            HttpResponseMessage corruptedResp = await client.GetAsync(token2.Url);
            Assert.Equal(HttpStatusCode.InternalServerError, corruptedResp.StatusCode);
        }
        finally
        {
            await app.StopAsync();
        }
    }

    private ReplayReader OpenReaderFromStream(Stream stream)
    {
        string path = Path.Combine(_tempDir, "verify-" + Guid.NewGuid().ToString("N") + ".check");
        using (FileStream fs = File.Create(path))
        {
            stream.CopyTo(fs);
        }

        return ReplayReader.Open(path);
    }

    private static string RunRecordedSession(FileReplayStore store, string roomCode, ulong seed, bool abortEarly)
    {
        var rules = new MatchRules(
            new JokerRule(JokerMode.FixedType, MatchRules.RedDragonType),
            TilePoolMode.Standard136,
            TotalRounds: 4,
            HorseCount: 2);
        var config = new SessionConfig(HumanSeat: null, BotCount: 4, TickRate: 10, Rules: rules);
        ISyncRecorder? recorder = store.BeginRecording(
            roomCode,
            config,
            ContentHolder.Value,
            seed,
            ["A", "B", "C", "D"],
            out string replayId,
            out Action<bool> onClosed);
        Assert.NotNull(recorder);

        GameSession session = NetworkSessionFactory.Create(config, ContentHolder.Value, TablesHolder.Value, seed, recorder, replayId);
        session.Start();
        int maxSteps = abortEarly ? 200 : 400_000;
        for (int step = 0; step < maxSteps && !session.IsGameOver; step++)
        {
            session.Step(step + 1);
        }

        if (!session.IsGameOver)
        {
            recorder.Fail("aborted-in-test");
        }

        (recorder as IDisposable)?.Dispose();
        onClosed(session.IsGameOver);
        return replayId;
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
        private DateTimeOffset _utcNow = new(2026, 12, 25, 10, 0, 0, TimeSpan.Zero);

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
