using System.Globalization;
using Mahjong.Core.Bot;
using Mahjong.Core.Content;
using Mahjong.Core.Content.Tables;
using Mahjong.Core.Flow;
using Mahjong.Core.Protocol;
using Mahjong.Core.Rules;
using Mahjong.Session;
using Mahjong.Session.Replay;
using Mahjong.Session.Sync;
using Mahjong.Tests.Session.Support;
using Mahjong.Tests.Support;
using Xunit;

namespace Mahjong.Tests.Session;

public sealed class MatchRulesSessionTests
{
    private const int MaxSteps = 400_000;

    private static readonly Lazy<ContentCatalog> ContentHolder =
        new(static () => ContentCatalog.Load(RepoPaths.ContentDirectory));

    private static readonly Lazy<TableCatalog> TablesHolder =
        new(static () => TableCatalog.Load(RepoPaths.TablesDirectory));

    [Fact]
    public void NoJoker_FourRounds_ZeroHorses_AllSixMirrorsMatch()
    {
        MatchRules rules = new(new JokerRule(JokerMode.None, null), TilePoolMode.Standard136, TotalRounds: 4, HorseCount: 0);
        GameSession authority = RunAndVerifyMirrors(rules, seed: 2026122501UL);

        Assert.Equal(4, authority.RoundResults.Count);
        Assert.Equal(default, authority.CurrentJoker);
        Assert.Null(authority.CurrentJokerIndicator);
    }

    [Fact]
    public void BotDifficulty_PassedThroughLocalAndNetworkSessionFactories()
    {
        string RunLocal(BotDifficulty diff)
        {
            MatchRules rules = MatchRules.Default with { TotalRounds = 4, BotDifficulty = diff };
            GameSession s = LocalSessionFactory.CreateFourBots(ContentHolder.Value, TablesHolder.Value, 2026122699UL, tickRate: 10, rules: rules);
            s.Start();
            DriveToEnd(s);
            return StateHash.Compute(s.State);
        }

        string RunNetwork(BotDifficulty diff)
        {
            MatchRules rules = MatchRules.Default with { TotalRounds = 4, BotDifficulty = diff };
            SessionConfig cfg = new(HumanSeat: null, BotCount: GameState.PlayerCount, TickRate: 10, Rules: rules);
            GameSession s = Mahjong.Session.Network.NetworkSessionFactory.Create(cfg, ContentHolder.Value, TablesHolder.Value, 2026122699UL);
            s.Start();
            DriveToEnd(s);
            return StateHash.Compute(s.State);
        }

        string easyLocal = RunLocal(BotDifficulty.Easy);
        string normalLocal = RunLocal(BotDifficulty.Normal);
        string hardLocal = RunLocal(BotDifficulty.Hard);

        Assert.Equal(easyLocal, RunNetwork(BotDifficulty.Easy));
        Assert.Equal(normalLocal, RunNetwork(BotDifficulty.Normal));
        Assert.Equal(hardLocal, RunNetwork(BotDifficulty.Hard));
        Assert.NotEqual(easyLocal, normalLocal);
        Assert.NotEqual(normalLocal, hardLocal);
    }

    [Fact]
    public void WhiteDragonJoker_NoHonors112_NeverDealsWindsOrOtherDragons()
    {
        MatchRules rules = new(
            new JokerRule(JokerMode.FixedType, MatchRules.WhiteDragonType),
            TilePoolMode.NoHonors108,
            TotalRounds: 4,
            HorseCount: 2);
        GameSession authority = RunAndVerifyMirrors(rules, seed: 2026122502UL);

        Assert.Equal(4, authority.RoundResults.Count);
        Assert.Equal(MatchRules.WhiteDragonTypeId, authority.CurrentJoker.Id);
        AssertOnlyInPool(authority.State, rules);
    }

    [Theory]
    [InlineData(TilePoolMode.Standard136, 136)]
    [InlineData(TilePoolMode.NoHonors108, 108)]
    public void FlipIndicator_AllSixMirrorsMatch_AndIndicatorPrecedesHorses(TilePoolMode pool, int expectedDeck)
    {
        MatchRules rules = new(new JokerRule(JokerMode.FlipIndicator, null), pool, TotalRounds: 4, HorseCount: 4);
        GameSession authority = RunAndVerifyMirrors(rules, seed: 2026122503UL);

        Assert.Equal(expectedDeck, rules.DeckTileCount);
        Assert.Equal(4, authority.RoundResults.Count);
        Assert.NotNull(authority.CurrentJokerIndicator);
        Tile indicator = authority.CurrentJokerIndicator!.Value;
        Assert.Equal(MatchRules.ResolveFlippedJoker(indicator.Type), authority.CurrentJoker);
        Assert.True(authority.State.Revealed.Count >= 1);
        Assert.Equal(indicator, authority.State.Revealed[0]);
        AssertOnlyInPool(authority.State, rules);
    }

    [Fact]
    public void SixteenRounds_EightHorses_CompletesCleanly()
    {
        MatchRules rules = new(
            new JokerRule(JokerMode.FixedType, MatchRules.RedDragonType),
            TilePoolMode.Standard136,
            TotalRounds: 16,
            HorseCount: 8);
        GameSession authority = RunAndVerifyMirrors(rules, seed: 2026122504UL);

        Assert.Equal(16, authority.RoundResults.Count);
        Assert.Equal(16, authority.State.RoundNo);
    }

    [Fact]
    public void CustomRules_ReplayRecordAndPanoramaMirror_MatchTrailerHash()
    {
        MatchRules rules = new(new JokerRule(JokerMode.FlipIndicator, null), TilePoolMode.NoHonors108, TotalRounds: 4, HorseCount: 2, BotDifficulty: BotDifficulty.Hard);
        SessionConfig config = new(HumanSeat: null, BotCount: GameState.PlayerCount, TickRate: 10, Rules: rules);

        using ReplayTempDirectory temp = new();
        string path = temp.PathOf("custom-flip-108.mjr");
        using (ReplayRecorder recorder = new(ReplayWriter.Create(path, BuildHeader(config, 2026122505UL))))
        {
            GameSession authority = LocalSessionFactory.CreateFourBots(
                ContentHolder.Value,
                TablesHolder.Value,
                2026122505UL,
                tickRate: 10,
                recorder: recorder,
                rules: rules);
            authority.Start();
            DriveToEnd(authority);
            Assert.False(recorder.IsFailed);
        }

        using ReplaySource source = ReplaySource.Open(path, ContentHolder.Value);
        Assert.Equal(4, source.Rounds.Count);
        MatchRules decodedRules = MatchRulesCodec.ParseOrDefault(source.Header.Settings, ContentHolder.Value);
        Assert.Equal(rules, decodedRules);

        var mirrorChannel = new MirrorSyncChannel(SyncStreamViewer.Panorama);
        var sink = new DetachablePresentationSink(NullPresentationSink.Instance);
        GameSession mirror = LocalSessionFactory.CreateMirror(
            config,
            ContentHolder.Value,
            TablesHolder.Value,
            mirrorChannel,
            presentation: sink);
        mirror.Start();
        foreach (ReplayFrame frame in source.Frames)
        {
            mirrorChannel.Enqueue(frame.Record);
        }

        new MirrorCatchupRunner(mirror, mirrorChannel, sink).RunToCompletion();
        Assert.True(mirror.IsGameOver);
        Assert.Equal(4, mirror.RoundResults.Count);
        string mirrorHash = StateHash.ComputePublicView(mirror.State, SyncStreamViewer.PanoramaSeat);
        Assert.Equal(source.FinalStateHash.ToArray(), Convert.FromHexString(mirrorHash));
    }

    private static GameSession RunAndVerifyMirrors(MatchRules rules, ulong seed)
    {
        SessionConfig config = new(HumanSeat: null, BotCount: GameState.PlayerCount, TickRate: 10, Rules: rules);
        GameSession authority = LocalSessionFactory.CreateFourBots(
            ContentHolder.Value,
            TablesHolder.Value,
            seed,
            tickRate: 10,
            rules: rules);
        SyncStreamHub hub = authority.StreamHub!;
        authority.Start();
        DriveToEnd(authority);

        SyncStreamViewer[] viewers =
        [
            SyncStreamViewer.ForSeat(0),
            SyncStreamViewer.ForSeat(1),
            SyncStreamViewer.ForSeat(2),
            SyncStreamViewer.ForSeat(3),
            SyncStreamViewer.Spectator,
            SyncStreamViewer.Panorama,
        ];

        foreach (SyncStreamViewer viewer in viewers)
        {
            var channel = new MirrorSyncChannel(viewer);
            var sink = new DetachablePresentationSink(NullPresentationSink.Instance);
            GameSession mirror = LocalSessionFactory.CreateMirror(
                config,
                ContentHolder.Value,
                TablesHolder.Value,
                channel,
                presentation: sink);
            mirror.Start();
            ISyncStream stream = viewer.Kind switch
            {
                SyncStreamViewerKind.Seat => hub.ForSeat(viewer.Seat),
                SyncStreamViewerKind.Spectator => hub.ForSpectator(),
                _ => hub.ForPanorama(),
            };
            foreach (SyncRecord record in stream.GetRecordsFrom(1))
            {
                channel.Enqueue(record);
            }

            new MirrorCatchupRunner(mirror, channel, sink).RunToCompletion();
            Assert.True(mirror.IsGameOver);
            Assert.Equal(rules.TotalRounds, mirror.RoundResults.Count);
            Assert.Equal(authority.CurrentJoker, mirror.CurrentJoker);
            Assert.Equal(
                StateHash.ComputePublicView(authority.State, viewer.Seat),
                StateHash.ComputePublicView(mirror.State, viewer.Seat));
        }

        return authority;
    }

    private static void DriveToEnd(GameSession session)
    {
        int steps = 0;
        while (!session.IsGameOver)
        {
            Assert.True(steps < MaxSteps, $"会话未在 {MaxSteps} 拍内终局。");
            session.Step(session.Tick + 1);
            steps++;
        }
    }

    private static void AssertOnlyInPool(GameState state, MatchRules rules)
    {
        void Check(Tile tile)
        {
            if (!tile.IsUnknown)
            {
                Assert.True(rules.IsTileTypeInPool(tile.Type.Id), $"牌种 {tile.Type.Id} 不应在牌池 {rules.FormatSummary()} 中。");
            }
        }

        foreach (Tile tile in state.Wall.Items) Check(tile);
        foreach (Tile tile in state.Revealed.Items) Check(tile);
        foreach (PlayerState player in state.Players)
        {
            foreach (Tile tile in player.Hand.Items) Check(tile);
            foreach (Tile tile in player.Discards.Items) Check(tile);
            foreach (Meld meld in player.Melds)
            {
                foreach (Tile tile in meld.Tiles) Check(tile);
            }
        }
    }

    private static ReplayHeader BuildHeader(SessionConfig config, ulong seed)
    {
        ReplaySeatInfo[] seats = new ReplaySeatInfo[ReplayFormat.SeatCount];
        for (byte seat = 0; seat < seats.Length; seat++)
        {
            seats[seat] = new ReplaySeatInfo(
                seat,
                new byte[ReplayFormat.ContentHashSize],
                "玩家" + (seat + 1).ToString(CultureInfo.InvariantCulture),
                0,
                true);
        }

        List<ReplaySettingsEntry> settings =
        [
            new(ReplayFormat.RulesKey, RulesVersion.Value.ToString(CultureInfo.InvariantCulture)),
            new(ReplayFormat.TurnTimeoutKey, config.TurnTimeoutTicks.ToString(CultureInfo.InvariantCulture)),
            new(ReplayFormat.ResponseTimeoutKey, config.ResponseTimeoutTicks.ToString(CultureInfo.InvariantCulture)),
        ];
        if (config.Rules is not null)
        {
            settings.AddRange(MatchRulesCodec.ToReplaySettings(config.Rules));
        }

        return new ReplayHeader(
            ProtocolVersion.Value,
            RulesVersion.Value,
            ContentHolder.Value.ContentHash,
            (byte)config.TickRate,
            unchecked((long)seed),
            createdAtUnixMs: 0,
            ReplayFormat.SeatCount,
            seats,
            settings);
    }
}
