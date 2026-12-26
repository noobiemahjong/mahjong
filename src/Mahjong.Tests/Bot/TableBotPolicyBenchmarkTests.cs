using System.Diagnostics;
using Mahjong.Core.Bot;
using Mahjong.Core.Content;
using Mahjong.Core.Rules;
using Mahjong.Session;
using Mahjong.Tests.Content.Tables;
using Mahjong.Tests.Support;
using Xunit;
using Xunit.Abstractions;

namespace Mahjong.Tests.Bot;

/// <summary>
/// <see cref="TableBotPolicy"/> 性能基线测试（M4 T-1 / M2.5 T-5b）：
/// 10,000 次真实发牌决策采样 p99 &lt; 1ms；4 Bot 8 局全自动端到端 &lt; 5s。
/// </summary>
[Collection("table-catalog")]
public sealed class TableBotPolicyBenchmarkTests
{
    private const int WarmupIterations = 200;
    private const int SampleIterations = 10_000;
    private const double OneMillisecondNanoseconds = 1_000_000.0;
    private const double FiveSecondsMilliseconds = 5_000.0;

    private readonly TableCatalogFixture _fixture;
    private readonly ITestOutputHelper _output;

    public TableBotPolicyBenchmarkTests(TableCatalogFixture fixture, ITestOutputHelper output)
    {
        _fixture = fixture;
        _output = output;
    }

    [Fact]
    [Trait("Category", "Benchmark")]
    public void Decide_RealDealtPosition_10kSamples_P99UnderOneMillisecond()
    {
        var wins = new WinChecker(_fixture.Catalog);
        var verifier = new CardAndSkillVerifier(wins, BotTestSupport.Joker);
        var policy = new TableBotPolicy(_fixture.Catalog, wins, verifier, BotTestSupport.Joker);

        GameState state = BotTestSupport.NewState();
        state.Deal(new Pcg32(20261029), bankerSeat: 0);
        state.DrawFromWall(0);
        PlayerState self = state.Players[0];
        var context = new BotContext(state, self, [SkillId.SelfDrawn, SkillId.SelfDrawnWith7Pairs, SkillId.Kong], new Pcg32(1));

        BotDecision firstDecision = policy.Decide(context);
        Assert.True(firstDecision.Skill.HasValue || firstDecision.Card.HasValue);

        for (int i = 0; i < WarmupIterations; i++)
        {
            _ = policy.Decide(context);
        }

        // 先回收前序测试留下的垃圾，避免采样期间触发 STW GC 拉高 p99。
        GC.Collect();
        GC.WaitForPendingFinalizers();
        GC.Collect();

        long[] samples = new long[SampleIterations];
        for (int i = 0; i < SampleIterations; i++)
        {
            long start = Stopwatch.GetTimestamp();
            _ = policy.Decide(context);
            samples[i] = Stopwatch.GetTimestamp() - start;
        }

        Array.Sort(samples);
        double nsPerTick = 1_000_000_000.0 / Stopwatch.Frequency;
        double medianNs = ((samples[(SampleIterations / 2) - 1] + samples[SampleIterations / 2]) / 2.0) * nsPerTick;
        int p99Index = (int)Math.Ceiling(SampleIterations * 0.99) - 1;
        double p99Ns = samples[p99Index] * nsPerTick;
        double maxNs = samples[SampleIterations - 1] * nsPerTick;

        _output.WriteLine(
            $"TableBotPolicy.Decide 真实发牌局面 warmup={WarmupIterations} samples={SampleIterations} "
            + $"median={medianNs:F1} ns p99={p99Ns:F1} ns max={maxNs:F1} ns");

        Assert.True(p99Ns < OneMillisecondNanoseconds, $"p99 {p99Ns:F1} ns exceeds 1 ms");
    }

    [Fact]
    [Trait("Category", "Benchmark")]
    public void FourBots_EightRounds_CompletesUnderFiveSeconds()
    {
        ContentCatalog content = ContentCatalog.Load(RepoPaths.ContentDirectory);
        GameSession session = LocalSessionFactory.CreateFourBots(content, _fixture.Catalog, 20261031UL, tickRate: 10);
        session.Start();

        var sw = Stopwatch.StartNew();
        int steps = 0;
        while (!session.IsGameOver)
        {
            Assert.True(steps < 200_000, "Four-bot session did not terminate within max steps.");
            session.Step(session.Tick + 1);
            steps++;
        }

        sw.Stop();
        int wins = session.RoundResults.Count(r => !r.IsDraw);
        _output.WriteLine($"TableBotPolicy 4 Bot 8 rounds seed=20261031 elapsed={sw.Elapsed.TotalMilliseconds:F2} ms steps={steps} wins={wins}/8");
        Assert.Equal(8, session.RoundResults.Count);
        Assert.True(sw.Elapsed.TotalMilliseconds < FiveSecondsMilliseconds, $"elapsed {sw.Elapsed.TotalMilliseconds:F2} ms exceeds 5 s");
    }
}
