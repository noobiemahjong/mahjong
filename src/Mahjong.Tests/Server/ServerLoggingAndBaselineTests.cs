using System.Diagnostics;
using System.Text.Json;
using Mahjong.Core.Content;
using Mahjong.Core.Content.Tables;
using Mahjong.Server.Logging;
using Mahjong.Session;
using Mahjong.Session.Network;
using Mahjong.Session.Sync;
using Mahjong.Tests.Support;
using Xunit;
using Xunit.Abstractions;

namespace Mahjong.Tests.Server;

public sealed class ServerLoggingAndBaselineTests(ITestOutputHelper output)
{
    private static readonly Lazy<ContentCatalog> ContentHolder =
        new(static () => ContentCatalog.Load(RepoPaths.ContentDirectory));

    private static readonly Lazy<TableCatalog> TablesHolder =
        new(static () => TableCatalog.Load(RepoPaths.TablesDirectory));

    [Fact]
    public void JsonLineLogger_FormatsValidSingleLineJson_FiltersLevel_AndExtractsRoom()
    {
        var writer = new StringWriter();
        var logger = new JsonLineLogger(ServerLogLevel.Info, writer);
        Action<string> callback = logger.AsCallback();

        logger.Log(ServerLogLevel.Debug, "debug_skip", "should be filtered");
        callback("room-manager: created room=ABC234 maxPlayers=4 hasPassword=false");
        callback("replay-store: sha256 mismatch id=deadbeef expected=00 actual=ff");

        string[] lines = writer.ToString()
            .Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries);
        Assert.Equal(2, lines.Length);

        using JsonDocument doc1 = JsonDocument.Parse(lines[0]);
        Assert.Equal("info", doc1.RootElement.GetProperty("level").GetString());
        Assert.Equal("ABC234", doc1.RootElement.GetProperty("room").GetString());
        Assert.True(doc1.RootElement.TryGetProperty("ts", out _));

        using JsonDocument doc2 = JsonDocument.Parse(lines[1]);
        Assert.Equal("error", doc2.RootElement.GetProperty("level").GetString());
        Assert.False(doc2.RootElement.TryGetProperty("room", out _));
    }

    [Fact]
    public void Baseline_FourPlayerSession_TickP99AndMemoryPerRoom()
    {
        const int roomCount = 10;
        ContentCatalog content = ContentHolder.Value;
        TableCatalog tables = TablesHolder.Value;

        GC.Collect();
        GC.WaitForPendingFinalizers();
        GC.Collect();
        long memBefore = GC.GetTotalMemory(forceFullCollection: true);

        List<GameSession> sessions = [];
        for (int i = 0; i < roomCount; i++)
        {
            var config = new SessionConfig(HumanSeat: null, BotCount: 4, TickRate: 10);
            GameSession s = NetworkSessionFactory.Create(config, content, tables, 20261225UL + (ulong)i);
            s.Start();
            sessions.Add(s);
        }

        List<double> tickDurationsMs = new(capacity: 200);
        for (int tick = 1; tick <= 200; tick++)
        {
            long start = Stopwatch.GetTimestamp();
            sessions[0].Step(tick);
            long elapsed = Stopwatch.GetTimestamp() - start;
            tickDurationsMs.Add(elapsed * 1000.0 / Stopwatch.Frequency);
        }

        tickDurationsMs.Sort();
        double p99Ms = tickDurationsMs[(int)Math.Ceiling(tickDurationsMs.Count * 0.99) - 1];
        double avgMs = tickDurationsMs.Average();

        long memAfter = GC.GetTotalMemory(forceFullCollection: true);
        double kbPerRoom = Math.Max(0, memAfter - memBefore) / (double)roomCount / 1024.0;

        output.WriteLine($"BASELINE 4p tick avg={avgMs:F3}ms p99={p99Ms:F3}ms (budget=100ms)");
        output.WriteLine($"BASELINE memory per room ({roomCount} rooms) = {kbPerRoom:F1} KB");

        Assert.True(p99Ms < 50.0, $"4-player tick p99 {p99Ms:F3}ms exceeded 50ms safety margin.");
    }
}
