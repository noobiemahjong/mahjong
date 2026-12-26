using Mahjong.Core.Bot;
using Mahjong.Core.Content;
using Mahjong.Core.Content.Tables;
using Mahjong.Core.Protocol;
using Mahjong.Core.Rules;
using Mahjong.Session;
using Mahjong.Session.Replay;
using Mahjong.Tests.Support;
using Xunit;

namespace Mahjong.Tests.Rules;

public sealed class MatchRulesTests
{
    [Fact]
    public void DeckSizes_MatchStandardAndNoHonorsRules()
    {
        MatchRules standard = MatchRules.Default;
        Assert.Equal(136, standard.DeckTileCount);
        Assert.Equal(136, standard.BuildPhysicalTileIds().Length);
        Assert.True(standard.IsTileTypeInPool(MatchRules.RedDragonTypeId));
        Assert.True(standard.IsTileTypeInPool(27)); // 东

        MatchRules noHonorsNone = new(new JokerRule(JokerMode.None, null), TilePoolMode.NoHonors108, 8, 4);
        Assert.Equal(108, noHonorsNone.DeckTileCount);
        ushort[] noneIds = noHonorsNone.BuildPhysicalTileIds();
        Assert.Equal(108, noneIds.Length);
        Assert.All(noneIds, id => Assert.InRange(id, (ushort)1, (ushort)108));

        MatchRules noHonorsFlip = new(new JokerRule(JokerMode.FlipIndicator, null), TilePoolMode.NoHonors108, 8, 4);
        Assert.Equal(108, noHonorsFlip.DeckTileCount);

        MatchRules noHonorsRed = new(new JokerRule(JokerMode.FixedType, MatchRules.RedDragonType), TilePoolMode.NoHonors108, 8, 4);
        Assert.Equal(112, noHonorsRed.DeckTileCount);
        Assert.True(noHonorsRed.IsTileTypeInPool(MatchRules.RedDragonTypeId));
        Assert.False(noHonorsRed.IsTileTypeInPool(MatchRules.WhiteDragonTypeId));
        Assert.False(noHonorsRed.IsTileTypeInPool(27));
        ushort[] redIds = noHonorsRed.BuildPhysicalTileIds();
        Assert.Equal(4, redIds.Count(id => (id - 1) / 4 == MatchRules.RedDragonTypeId));

        MatchRules noHonorsWhite = new(new JokerRule(JokerMode.FixedType, MatchRules.WhiteDragonType), TilePoolMode.NoHonors108, 8, 4);
        Assert.Equal(112, noHonorsWhite.DeckTileCount);
        Assert.True(noHonorsWhite.IsTileTypeInPool(MatchRules.WhiteDragonTypeId));
        Assert.False(noHonorsWhite.IsTileTypeInPool(MatchRules.RedDragonTypeId));
        Assert.False(noHonorsWhite.IsTileTypeInPool(30));
        ushort[] whiteIds = noHonorsWhite.BuildPhysicalTileIds();
        Assert.Equal(4, whiteIds.Count(id => (id - 1) / 4 == MatchRules.WhiteDragonTypeId));
    }

    [Theory]
    [InlineData(0, 1)]   // 1万 -> 2万
    [InlineData(8, 0)]   // 9万 -> 1万
    [InlineData(17, 9)]  // 9筒 -> 1筒
    [InlineData(26, 18)] // 9条 -> 1条
    [InlineData(27, 28)] // 东 -> 南
    [InlineData(30, 27)] // 北 -> 东
    [InlineData(31, 32)] // 中 -> 发
    [InlineData(33, 31)] // 白 -> 中
    public void ResolveFlippedJoker_WrapsWithinEachSuit(ushort indicatorId, ushort expectedJokerId)
    {
        TileType indicator = MatchRules.TileTypeFromId(indicatorId);
        TileType actual = MatchRules.ResolveFlippedJoker(indicator);
        Assert.Equal(expectedJokerId, actual.Id);
        Assert.Equal(indicator.Suit, actual.Suit);
    }

    [Fact]
    public void MatchRulesCodec_RoundTripsWelcomeAndReplaySettings()
    {
        ContentCatalog content = ContentCatalog.Load(RepoPaths.ContentDirectory);
        MatchRules custom = new(new JokerRule(JokerMode.FlipIndicator, null), TilePoolMode.NoHonors108, 16, 8, BotDifficulty.Hard);

        WelcomeSetting[] welcome = MatchRulesCodec.ToWelcomeSettings(custom);
        Assert.Equal(custom, MatchRulesCodec.ParseOrDefault(welcome, content));

        ReplaySettingsEntry[] replay = MatchRulesCodec.ToReplaySettings(custom);
        Assert.Equal(custom, MatchRulesCodec.ParseOrDefault(replay, content));

        Assert.Equal(MatchRules.FromContent(content), MatchRulesCodec.ParseOrDefault((IReadOnlyList<WelcomeSetting>?)null, content));
        Assert.Equal(MatchRules.FromContent(content), MatchRulesCodec.ParseOrDefault((IReadOnlyList<ReplaySettingsEntry>?)null, content));

        // 缺失 botDifficulty 的旧握手/旧回放自动回退 Normal。
        WelcomeSetting[] legacyWelcome = welcome.Where(s => s.Key != MatchRulesCodec.BotDifficultyKey).ToArray();
        Assert.Equal(BotDifficulty.Normal, MatchRulesCodec.ParseOrDefault(legacyWelcome, content).BotDifficulty);

        Assert.Throws<ArgumentOutOfRangeException>(() =>
            (MatchRules.Default with { BotDifficulty = (BotDifficulty)99 }).Validate());
    }

    [Fact]
    public void TenpaiAndRemaining_FilterOutHonorsInNoHonorsPool()
    {
        TableCatalog tables = TableCatalog.Load(RepoPaths.TablesDirectory);
        var wins = new WinChecker(tables);
        var analyzer = new TenpaiAnalyzer(wins);
        MatchRules noHonorsNone = new(new JokerRule(JokerMode.None, null), TilePoolMode.NoHonors108, 8, 4);

        // 13 张幺九缺白板：无过滤时应听白板；在无风箭牌池过滤后应剔除全部风/箭。
        Tile[] orphanWait =
        [
            MakeTile(0, 0), MakeTile(8, 0),
            MakeTile(9, 0), MakeTile(17, 0),
            MakeTile(18, 0), MakeTile(26, 0),
            MakeTile(27, 0), MakeTile(28, 0), MakeTile(29, 0), MakeTile(30, 0),
            MakeTile(31, 0), MakeTile(32, 0),
            MakeTile(33, 0),
        ];

        IReadOnlyList<TileType> unfiltered = analyzer.GetWaits(orphanWait, [], default);
        Assert.Contains(unfiltered, t => t.Id >= 27);

        IReadOnlyList<TileType> filtered = analyzer.GetWaits(orphanWait, [], default, noHonorsNone.IsTileTypeInPool);
        Assert.DoesNotContain(filtered, t => t.Id >= 27);

        int[] visible = new int[VisibleTileCounter.TileTypeCount];
        int[] remaining = VisibleTileCounter.Remaining(visible, noHonorsNone.IsTileTypeInPool);
        for (int typeId = 0; typeId < 27; typeId++)
        {
            Assert.Equal(4, remaining[typeId]);
        }

        for (int typeId = 27; typeId < VisibleTileCounter.TileTypeCount; typeId++)
        {
            Assert.Equal(0, remaining[typeId]);
        }
    }

    [Fact]
    public void FormatSummary_IncludesActualDeckCountWhenFixedJokerAddedBack()
    {
        Assert.Equal("红中鬼 · 136张 · 8局 · 4马 · 普通AI", MatchRules.Default.FormatSummary());
        Assert.Equal(
            "白板鬼 · 112张 · 8局 · 4马 · 简单AI",
            new MatchRules(new JokerRule(JokerMode.FixedType, MatchRules.WhiteDragonType), TilePoolMode.NoHonors108, 8, 4, BotDifficulty.Easy).FormatSummary());
        Assert.Equal(
            "翻鬼 · 108张 · 4局 · 2马 · 困难AI",
            new MatchRules(new JokerRule(JokerMode.FlipIndicator, null), TilePoolMode.NoHonors108, 4, 2, BotDifficulty.Hard).FormatSummary());
        Assert.Equal(
            "无鬼 · 136张 · 16局 · 0马 · 普通AI",
            new MatchRules(new JokerRule(JokerMode.None, null), TilePoolMode.Standard136, 16, 0).FormatSummary());
    }

    private static Tile MakeTile(ushort typeId, int copy) =>
        new((ushort)((typeId * 4) + copy + 1), MatchRules.TileTypeFromId(typeId));
}
