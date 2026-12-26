using System.Diagnostics;
using Mahjong.Core.Bot;
using Mahjong.Core.Content;
using Mahjong.Core.Rules;
using Mahjong.Session;
using Mahjong.Session.Sync;
using Mahjong.Tests.Content.Tables;
using Mahjong.Tests.Support;
using Xunit;
using Xunit.Abstractions;

namespace Mahjong.Tests.Bot;

/// <summary>
/// 三难度 Bot 混合对战 Benchmark：
/// 均衡轮换 3 种四座配比（[E,N,H,E] / [E,N,H,N] / [E,N,H,H]）× 4 座旋转 = 12 场/组，
/// 统计各难度的平均/P95 思考耗时、单局胡牌率、整场头名率、场均净胜分、胡牌牌型占比及包三家/承包被罚次数。
/// </summary>
[Collection("table-catalog")]
public sealed class BotDifficultyBenchmarkTests
{
    private const int SeedGroupCount = 100; // 100 × 12 = 1200 场 × 8 局 = 9600 局，每难度 1600 个座位场次
    private const int TickRate = 10;
    private const double MaxHardP95Ms = 5.0;

    private static readonly BotDifficulty[][] BaseLineups =
    [
        [BotDifficulty.Easy, BotDifficulty.Normal, BotDifficulty.Hard, BotDifficulty.Easy],
        [BotDifficulty.Easy, BotDifficulty.Normal, BotDifficulty.Hard, BotDifficulty.Normal],
        [BotDifficulty.Easy, BotDifficulty.Normal, BotDifficulty.Hard, BotDifficulty.Hard],
    ];

    private readonly TableCatalogFixture _fixture;
    private readonly ITestOutputHelper _output;

    public BotDifficultyBenchmarkTests(TableCatalogFixture fixture, ITestOutputHelper output)
    {
        _fixture = fixture;
        _output = output;
    }

    [Fact]
    [Trait("Category", "Benchmark")]
    public void MixedThreeDifficultyMatch_1200Games_ReportsStrengthLatencyAndHandTypes()
    {
        ContentCatalog content = ContentCatalog.Load(RepoPaths.ContentDirectory);
        MatchRules rules = MatchRules.FromContent(content);
        TileType joker = rules.Joker.Mode == JokerMode.FixedType && rules.Joker.Type is { } jt ? jt : default;

        var schedule = new List<(ulong Seed, BotDifficulty[] SeatDiffs)>(
            SeedGroupCount * BaseLineups.Length * GameState.PlayerCount);
        for (int group = 0; group < SeedGroupCount; group++)
        {
            for (int lineupIndex = 0; lineupIndex < BaseLineups.Length; lineupIndex++)
            {
                BotDifficulty[] baseLineup = BaseLineups[lineupIndex];
                for (int rotation = 0; rotation < GameState.PlayerCount; rotation++)
                {
                    var seatDiffs = new BotDifficulty[GameState.PlayerCount];
                    for (int seat = 0; seat < GameState.PlayerCount; seat++)
                    {
                        seatDiffs[seat] = baseLineup[(seat + rotation) % GameState.PlayerCount];
                    }

                    ulong seed = 2026122600UL + (ulong)schedule.Count;
                    schedule.Add((seed, seatDiffs));
                }
            }
        }

        int totalGames = schedule.Count;
        var perGameStats = new Dictionary<BotDifficulty, DifficultyStats>[totalGames];

        Parallel.For(0, totalGames, gameIndex =>
        {
            var localStats = new Dictionary<BotDifficulty, DifficultyStats>
            {
                [BotDifficulty.Easy] = new(),
                [BotDifficulty.Normal] = new(),
                [BotDifficulty.Hard] = new(),
            };
            var wins = new WinChecker(_fixture.Catalog);
            var verifier = new CardAndSkillVerifier(wins, joker);
            (ulong seed, BotDifficulty[] seatDiffs) = schedule[gameIndex];
            RunGame(content, rules, wins, verifier, joker, seed, seatDiffs, localStats);
            perGameStats[gameIndex] = localStats;
        });

        var statsByDifficulty = new Dictionary<BotDifficulty, DifficultyStats>
        {
            [BotDifficulty.Easy] = new(),
            [BotDifficulty.Normal] = new(),
            [BotDifficulty.Hard] = new(),
        };
        foreach (Dictionary<BotDifficulty, DifficultyStats> local in perGameStats)
        {
            foreach (BotDifficulty diff in new[] { BotDifficulty.Easy, BotDifficulty.Normal, BotDifficulty.Hard })
            {
                statsByDifficulty[diff].MergeFrom(local[diff]);
            }
        }

        int totalWins = 0;
        foreach (DifficultyStats s in statsByDifficulty.Values)
        {
            totalWins += s.Wins;
        }

        int actualTotalRounds = totalGames * rules.TotalRounds;
        int drawRounds = actualTotalRounds - totalWins;
        double nsPerTick = 1_000_000_000.0 / Stopwatch.Frequency;

        _output.WriteLine($"=== 三难度混合对战 Benchmark（{totalGames} 场 / {actualTotalRounds} 局，流局 {drawRounds} 局）===");
        _output.WriteLine("| 难度 | 决策数 | 平均耗时(ms) | P95耗时(ms) | 座位场次 | 单局胡牌率 | 整场头名率 | 场均净胜分 ± SE | 包罚(抢杠/杠爆/12张) |");
        _output.WriteLine("|---|---:|---:|---:|---:|---:|---:|---:|---:|");

        foreach (BotDifficulty diff in new[] { BotDifficulty.Easy, BotDifficulty.Normal, BotDifficulty.Hard })
        {
            DifficultyStats s = statsByDifficulty[diff];
            double avgMs = s.DecisionCount > 0 ? (s.TotalElapsedTicks * nsPerTick / 1_000_000.0) / s.DecisionCount : 0.0;
            double p95Ms = s.ComputePercentileMs(0.95, nsPerTick);
            double winRate = s.SeatRounds > 0 ? (100.0 * s.Wins / s.SeatRounds) : 0.0;
            double firstPlaceRate = s.SeatGames > 0 ? (100.0 * s.FirstPlaces / s.SeatGames) : 0.0;
            double avgScore = s.SeatGames > 0 ? ((double)s.TotalNetScore / s.SeatGames) : 0.0;
            double seScore = s.SeatGames > 1
                ? Math.Sqrt(Math.Max(0.0, (s.TotalNetScoreSq - (s.SeatGames * avgScore * avgScore)) / (s.SeatGames - 1)) / s.SeatGames)
                : 0.0;

            _output.WriteLine(
                $"| {diff} | {s.DecisionCount} | {avgMs:F4} | {p95Ms:F4} | {s.SeatGames} | {winRate:F2}% ({s.Wins}) | {firstPlaceRate:F2}% ({s.FirstPlaces}) | {avgScore:+0.00;-0.00;0.00} ± {seScore:F2} | {s.PenaltyEvents} ({s.RobbedKongPenalties}/{s.KongFlowerPenalties}/{s.TwelveCardPenalties}) |");
        }

        _output.WriteLine(string.Empty);
        _output.WriteLine("### 胡牌牌型占比（占该难度总胡牌次数；无鬼/杠上开花为叠加标签）");
        _output.WriteLine("| 难度 | 总胡牌 | 普通自摸 | 无鬼自摸 | 七对 | 杠上开花 | 十三幺 | 抢杠 | 12张承包赢 |");
        _output.WriteLine("|---|---:|---:|---:|---:|---:|---:|---:|---:|");

        foreach (BotDifficulty diff in new[] { BotDifficulty.Easy, BotDifficulty.Normal, BotDifficulty.Hard })
        {
            DifficultyStats s = statsByDifficulty[diff];
            _output.WriteLine(
                $"| {diff} | {s.Wins} | {Pct(s.RegularSelfDrawn, s.Wins)} | {Pct(s.NoJokerWins, s.Wins)} | {Pct(s.SevenPairsWins, s.Wins)} | {Pct(s.KongFlowerWins, s.Wins)} | {Pct(s.ThirteenOrphansWins, s.Wins)} | {Pct(s.RobbingKongWins, s.Wins)} | {Pct(s.TwelveCardsWins, s.Wins)} |");
        }

        double hardP95Ms = statsByDifficulty[BotDifficulty.Hard].ComputePercentileMs(0.95, nsPerTick);
        Assert.Equal(SeedGroupCount * BaseLineups.Length * GameState.PlayerCount, totalGames);
        Assert.True(hardP95Ms < MaxHardP95Ms, $"Hard P95 {hardP95Ms:F4} ms exceeded {MaxHardP95Ms} ms.");
    }

    private void RunGame(
        ContentCatalog content,
        MatchRules rules,
        WinChecker wins,
        CardAndSkillVerifier verifier,
        TileType joker,
        ulong seed,
        BotDifficulty[] seatDiffs,
        Dictionary<BotDifficulty, DifficultyStats> statsByDifficulty)
    {
        SessionConfig config = new(HumanSeat: null, BotCount: 4, TickRate: TickRate, Rules: rules);
        GameSession? session = null;

        var proxies = new IPlayerProxy[GameState.PlayerCount];
        for (byte seat = 0; seat < GameState.PlayerCount; seat++)
        {
            BotDifficulty diff = seatDiffs[seat];
            DifficultyStats stats = statsByDifficulty[diff];
            var inner = new TableBotPolicy(
                _fixture.Catalog,
                wins,
                verifier,
                joker,
                verifierProvider: () => session is null ? verifier : session.Verifier,
                isTileTypeInPool: rules.IsTileTypeInPool,
                difficulty: diff);
            var timed = new TimingBotPolicy(inner, stats);
            proxies[seat] = new BotPlayerProxy(
                seat,
                timed,
                TickRate,
                () => session is null ? 0 : session.CurrentStepTick,
                LocalUiPlayerProxy.CreateRobbingKongPredicate(wins, joker));
        }

        session = LocalSessionFactory.CreateAuthority(config, content, _fixture.Catalog, seed, proxies: proxies);
        session.Start();

        int steps = 0;
        while (!session.IsGameOver)
        {
            Assert.True(steps < 200_000, $"Mixed bot session seed={seed} did not terminate.");
            session.Step(session.Tick + 1);
            steps++;
        }

        Assert.Equal(rules.TotalRounds, session.RoundResults.Count);

        foreach (RoundResult round in session.RoundResults)
        {
            for (byte seat = 0; seat < GameState.PlayerCount; seat++)
            {
                DifficultyStats s = statsByDifficulty[seatDiffs[seat]];
                s.SeatRounds++;

                ScoreActionType seatFlags = round.SeatActionTypes[seat];
                if ((seatFlags & ScoreActionType.RobbingTheKongPayForEveryone) != 0)
                {
                    s.RobbedKongPenalties++;
                    s.PenaltyEvents++;
                }

                if ((seatFlags & ScoreActionType.KongUpFlowerPayForEveryone) != 0)
                {
                    s.KongFlowerPenalties++;
                    s.PenaltyEvents++;
                }

                if ((seatFlags & ScoreActionType.TwelveCardsConceded) != 0 && seat != round.WinnerSeat)
                {
                    s.TwelveCardPenalties++;
                    s.PenaltyEvents++;
                }
            }

            if (round.IsDraw)
            {
                continue;
            }

            byte w = round.WinnerSeat;
            DifficultyStats ws = statsByDifficulty[seatDiffs[w]];
            ws.Wins++;
            ScoreActionType wf = round.SeatActionTypes[w];

            if ((wf & ScoreActionType.ThirteenOrphans) != 0)
            {
                ws.ThirteenOrphansWins++;
            }
            else if ((wf & ScoreActionType.SevenPairs) != 0)
            {
                ws.SevenPairsWins++;
            }
            else if ((wf & ScoreActionType.RobbingTheKong) != 0)
            {
                ws.RobbingKongWins++;
            }
            else if ((wf & ScoreActionType.SelfDrawn) != 0)
            {
                ws.RegularSelfDrawn++;
            }

            if ((wf & ScoreActionType.NoJoker) != 0)
            {
                ws.NoJokerWins++;
            }

            if ((wf & ScoreActionType.KongUpFlower) != 0)
            {
                ws.KongFlowerWins++;
            }

            if ((wf & ScoreActionType.TwelveCardsConceded) != 0)
            {
                ws.TwelveCardsWins++;
            }
        }

        IReadOnlyList<short> finalScores = session.RoundResults[^1].TotalScores;
        short maxScore = finalScores.Max();
        byte firstSeat = GameState.PlayerCount;
        for (byte seat = 0; seat < GameState.PlayerCount; seat++)
        {
            if (finalScores[seat] == maxScore)
            {
                firstSeat = seat;
                break;
            }
        }

        for (byte seat = 0; seat < GameState.PlayerCount; seat++)
        {
            DifficultyStats s = statsByDifficulty[seatDiffs[seat]];
            s.SeatGames++;
            s.TotalNetScore += finalScores[seat];
            s.TotalNetScoreSq += (double)finalScores[seat] * finalScores[seat];
            if (seat == firstSeat)
            {
                s.FirstPlaces++;
            }
        }
    }

    private static string Pct(int count, int total) =>
        total > 0 ? $"{100.0 * count / total:F2}% ({count})" : "0.00% (0)";

    private sealed class TimingBotPolicy : IBotPolicy
    {
        private readonly IBotPolicy _inner;
        private readonly DifficultyStats _stats;

        public TimingBotPolicy(IBotPolicy inner, DifficultyStats stats)
        {
            _inner = inner;
            _stats = stats;
        }

        public BotDecision Decide(BotContext context)
        {
            long start = Stopwatch.GetTimestamp();
            BotDecision decision = _inner.Decide(context);
            long elapsed = Stopwatch.GetTimestamp() - start;
            _stats.RecordDecision(elapsed);
            return decision;
        }
    }

    private sealed class DifficultyStats
    {
        private readonly List<long> _samples = new(256);

        public long DecisionCount { get; private set; }
        public long TotalElapsedTicks { get; private set; }
        public int SeatGames { get; set; }
        public int SeatRounds { get; set; }
        public int FirstPlaces { get; set; }
        public long TotalNetScore { get; set; }
        public double TotalNetScoreSq { get; set; }
        public int Wins { get; set; }
        public int RegularSelfDrawn { get; set; }
        public int NoJokerWins { get; set; }
        public int SevenPairsWins { get; set; }
        public int KongFlowerWins { get; set; }
        public int ThirteenOrphansWins { get; set; }
        public int RobbingKongWins { get; set; }
        public int TwelveCardsWins { get; set; }
        public int PenaltyEvents { get; set; }
        public int RobbedKongPenalties { get; set; }
        public int KongFlowerPenalties { get; set; }
        public int TwelveCardPenalties { get; set; }

        public void RecordDecision(long elapsedTicks)
        {
            DecisionCount++;
            TotalElapsedTicks += elapsedTicks;
            _samples.Add(elapsedTicks);
        }

        public void MergeFrom(DifficultyStats other)
        {
            DecisionCount += other.DecisionCount;
            TotalElapsedTicks += other.TotalElapsedTicks;
            _samples.AddRange(other._samples);
            SeatGames += other.SeatGames;
            SeatRounds += other.SeatRounds;
            FirstPlaces += other.FirstPlaces;
            TotalNetScore += other.TotalNetScore;
            TotalNetScoreSq += other.TotalNetScoreSq;
            Wins += other.Wins;
            RegularSelfDrawn += other.RegularSelfDrawn;
            NoJokerWins += other.NoJokerWins;
            SevenPairsWins += other.SevenPairsWins;
            KongFlowerWins += other.KongFlowerWins;
            ThirteenOrphansWins += other.ThirteenOrphansWins;
            RobbingKongWins += other.RobbingKongWins;
            TwelveCardsWins += other.TwelveCardsWins;
            PenaltyEvents += other.PenaltyEvents;
            RobbedKongPenalties += other.RobbedKongPenalties;
            KongFlowerPenalties += other.KongFlowerPenalties;
            TwelveCardPenalties += other.TwelveCardPenalties;
        }

        public double ComputePercentileMs(double percentile, double nsPerTick)
        {
            if (_samples.Count == 0)
            {
                return 0.0;
            }

            _samples.Sort();
            int index = Math.Clamp((int)Math.Ceiling(_samples.Count * percentile) - 1, 0, _samples.Count - 1);
            return (_samples[index] * nsPerTick) / 1_000_000.0;
        }
    }
}
