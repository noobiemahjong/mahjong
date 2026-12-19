using Mahjong.Core.Rules;
using Mahjong.Tests.Content.Tables;
using Xunit;

namespace Mahjong.Tests.Rules;

/// <summary>
/// TenpaiAnalyzer 契约（C1/C2/C4）：常规听牌、单吊、七对听牌、鬼牌补位与鬼牌牌种命中、副露后听牌、
/// 第 5 张排除、14 张打出候选；并与「逐牌种加一张后 IsWin/IsSevenPairs」暴力结果交叉一致。
/// </summary>
[Collection("table-catalog")]
public sealed class TenpaiAnalyzerTests
{
    private const int AllTypes = 34;

    private readonly WinChecker _checker;
    private readonly TenpaiAnalyzer _analyzer;

    public TenpaiAnalyzerTests(TableCatalogFixture fixture)
    {
        ArgumentNullException.ThrowIfNull(fixture);
        _checker = new WinChecker(fixture.Catalog);
        _analyzer = new TenpaiAnalyzer(_checker);
    }

    private static int[] Ids(IEnumerable<TileType> types) => types.Select(type => (int)type.Id).ToArray();

    [Fact]
    public void Constructor_And_NullArguments_Throw()
    {
        Assert.Throws<ArgumentNullException>(() => new TenpaiAnalyzer(null!));
        Assert.Throws<ArgumentNullException>(() => _analyzer.GetWaits(null!, [], default));
        Assert.Throws<ArgumentNullException>(() => _analyzer.GetWaits([], null!, default));
        Assert.Throws<ArgumentNullException>(() => _analyzer.GetDiscardWaits(null!, [], default));
        Assert.Throws<ArgumentNullException>(() => _analyzer.GetDiscardWaits([], null!, default));
    }

    [Fact]
    public void GetWaits_Shanpon_ReturnsBothPairs()
    {
        List<Tile> hand = WinCheckerTestData.Hand(0, 0, 0, 1, 2, 3, 4, 5, 6, 7, 7, 17, 17);

        Assert.Equal([7, 17], Ids(_analyzer.GetWaits(hand, [], WinCheckerTestData.NoJoker)));
    }

    [Fact]
    public void GetWaits_JokerTypeItselfIsCandidate()
    {
        List<Tile> hand = WinCheckerTestData.Hand(0, 0, 0, 1, 2, 3, 4, 5, 6, 7, 7, 17, 17);

        Assert.Equal([7, 17, WinCheckerTestData.JokerTypeId], Ids(_analyzer.GetWaits(hand, [], WinCheckerTestData.Joker)));
    }

    [Fact]
    public void GetWaits_SingleWait_Tanki()
    {
        List<Tile> hand = WinCheckerTestData.Hand(0, 1, 2, 3, 4, 5, 9, 10, 11, 18, 19, 20, 8);

        Assert.Equal([8], Ids(_analyzer.GetWaits(hand, [], WinCheckerTestData.NoJoker)));
    }

    [Fact]
    public void GetWaits_SevenPairsTenpai_ReturnsLoneTile()
    {
        List<Tile> hand = WinCheckerTestData.Hand(0, 0, 2, 2, 4, 4, 6, 6, 8, 8, 10, 10, 12);

        Assert.Equal([12], Ids(_analyzer.GetWaits(hand, [], WinCheckerTestData.NoJoker)));
    }

    [Fact]
    public void GetWaits_UnionOfRegularAndSevenPairs_IsSortedAndDistinct()
    {
        // 既有常规听牌又有七对听牌的手牌：结果等于两路并集，升序不重复。
        List<Tile> hand = WinCheckerTestData.Hand(0, 0, 1, 1, 2, 2, 3, 3, 4, 4, 5, 5, 5);
        TileType none = WinCheckerTestData.NoJoker;

        int[] expected = _checker.GetWinningTypes(hand, [], none)
            .Concat(_checker.GetSevenPairsWinningTypes(hand, none))
            .Select(type => (int)type.Id)
            .Distinct()
            .Order()
            .ToArray();

        int[] actual = Ids(_analyzer.GetWaits(hand, [], none));
        Assert.Equal(expected, actual);
        Assert.NotEmpty(actual);
    }

    [Fact]
    public void GetWaits_SevenPairsWithJoker_CoversEveryType()
    {
        // 6 对 + 1 张鬼牌：任意一张牌都能与鬼牌配成第 7 对，集合覆盖全部 34 牌种。
        List<Tile> hand = WinCheckerTestData.Hand(0, 0, 1, 1, 2, 2, 3, 3, 4, 4, 5, 5, WinCheckerTestData.JokerTypeId);

        IReadOnlyList<TileType> waits = _analyzer.GetWaits(hand, [], WinCheckerTestData.Joker);

        Assert.Equal(AllTypes, waits.Count);
        Assert.Equal(Enumerable.Range(0, AllTypes), Ids(waits));
    }

    [Fact]
    public void GetWaits_AfterMeld_UsesRemainingHand()
    {
        List<Tile> hand = WinCheckerTestData.Hand(1, 2, 3, 4, 5, 6, 9, 9, 9, 17);
        List<Meld> melds = [WinCheckerTestData.Pong(0)];

        Assert.Equal([17], Ids(_analyzer.GetWaits(hand, melds, WinCheckerTestData.NoJoker)));
    }

    [Fact]
    public void GetWaits_TypeWithFourCopiesInMeld_IsExcluded()
    {
        // 2万3万 等 1万/4万；1万已在杠里占满 4 张，只剩 4万。
        List<Tile> hand = WinCheckerTestData.Hand(1, 2, 9, 10, 11, 18, 19, 20, 27, 27);
        List<Meld> melds = [WinCheckerTestData.Kong(MeldKind.KongExposed, 0)];

        Assert.Equal([3], Ids(_analyzer.GetWaits(hand, melds, WinCheckerTestData.NoJoker)));
    }

    [Theory]
    [InlineData(12)]
    [InlineData(14)]
    public void GetWaits_NonThirteen_ReturnsEmpty(int count)
    {
        List<Tile> hand = WinCheckerTestData.Hand(Enumerable.Range(0, count).ToArray());

        Assert.Empty(_analyzer.GetWaits(hand, [], WinCheckerTestData.NoJoker));
    }

    [Fact]
    public void GetWaits_NoTenpai_ReturnsEmpty()
    {
        List<Tile> hand = WinCheckerTestData.Hand(0, 2, 4, 6, 8, 10, 12, 14, 16, 18, 20, 22, 24);

        Assert.Empty(_analyzer.GetWaits(hand, [], WinCheckerTestData.NoJoker));
    }

    [Fact]
    public void GetWaits_MatchesBruteForce()
    {
        int[][] hands =
        [
            [0, 0, 0, 1, 2, 3, 4, 5, 6, 7, 7, 17, 17],
            [0, 1, 2, 3, 4, 5, 9, 10, 11, 18, 19, 20, 8],
            [0, 0, 1, 1, 2, 2, 3, 3, 4, 4, 5, 5, 6],
            [0, 0, 0, 0, 1, 1, 2, 2, 3, 3, 4, 4, 31],
            [0, 0, 1, 1, 2, 2, 3, 3, 4, 4, 5, 5, 5],
            [27, 27, 28, 28, 29, 29, 30, 30, 31, 31, 32, 32, 33],
            [0, 1, 2, 3, 4, 5, 6, 7, 8, 9, 9, 9, 31],
        ];
        foreach (TileType joker in new[] { WinCheckerTestData.NoJoker, WinCheckerTestData.Joker })
        {
            foreach (int[] typeIds in hands)
            {
                List<Tile> hand = WinCheckerTestData.Hand(typeIds);
                var expected = new List<int>();
                for (int typeId = 0; typeId < AllTypes; typeId++)
                {
                    if (typeIds.Count(id => id == typeId) >= 4)
                    {
                        continue;
                    }

                    List<Tile> full = [.. hand, RulesTestData.Physical(typeId, 3)];
                    if (_checker.IsWin(full, [], joker) || _checker.IsSevenPairs(full, joker))
                    {
                        expected.Add(typeId);
                    }
                }

                Assert.Equal(expected, Ids(_analyzer.GetWaits(hand, [], joker)));
            }
        }
    }

    [Fact]
    public void GetDiscardWaits_KeyIsDiscardedType()
    {
        List<Tile> hand = WinCheckerTestData.Hand(0, 0, 0, 1, 2, 3, 4, 5, 6, 7, 7, 17, 17, 33);

        IReadOnlyDictionary<ushort, IReadOnlyList<TileType>> result =
            _analyzer.GetDiscardWaits(hand, [], WinCheckerTestData.NoJoker);

        Assert.Equal([(ushort)33], result.Keys.ToArray());
        Assert.Equal([7, 17], Ids(result[33]));
    }

    [Fact]
    public void GetDiscardWaits_JokerTypeIsNeverACandidate()
    {
        List<Tile> hand = WinCheckerTestData.Hand(
            0, 0, 0, 1, 2, 3, 4, 5, 6, 7, 7, 17, 17, WinCheckerTestData.JokerTypeId);

        IReadOnlyDictionary<ushort, IReadOnlyList<TileType>> result =
            _analyzer.GetDiscardWaits(hand, [], WinCheckerTestData.Joker);

        Assert.False(result.ContainsKey(WinCheckerTestData.JokerTypeId));
        Assert.NotEmpty(result);
    }

    [Fact]
    public void GetDiscardWaits_DuplicateTypesYieldSingleKey()
    {
        // 打出 1万 三张里的任意一张结果相同：每牌种只出现一次。
        List<Tile> hand = WinCheckerTestData.Hand(0, 0, 0, 1, 2, 3, 4, 5, 6, 7, 7, 17, 17, 33);

        IReadOnlyDictionary<ushort, IReadOnlyList<TileType>> result =
            _analyzer.GetDiscardWaits(hand, [], WinCheckerTestData.NoJoker);

        Assert.Equal(result.Keys.Distinct().Count(), result.Count);
    }

    [Theory]
    [InlineData(13)]
    [InlineData(15)]
    public void GetDiscardWaits_NonFourteen_ReturnsEmpty(int count)
    {
        List<Tile> hand = WinCheckerTestData.Hand(Enumerable.Range(0, count).ToArray());

        Assert.Empty(_analyzer.GetDiscardWaits(hand, [], WinCheckerTestData.NoJoker));
    }

    [Fact]
    public void GetDiscardWaits_NoTenpaiAfterAnyDiscard_ReturnsEmpty()
    {
        List<Tile> hand = WinCheckerTestData.Hand(0, 2, 4, 6, 8, 10, 12, 14, 16, 18, 20, 22, 24, 26);

        Assert.Empty(_analyzer.GetDiscardWaits(hand, [], WinCheckerTestData.NoJoker));
    }

    [Fact]
    public void GetDiscardWaits_CountsMeldsInFoldedSize()
    {
        List<Tile> hand = WinCheckerTestData.Hand(1, 2, 3, 4, 5, 6, 9, 9, 9, 17, 33);
        List<Meld> melds = [WinCheckerTestData.Pong(0)];

        IReadOnlyDictionary<ushort, IReadOnlyList<TileType>> result =
            _analyzer.GetDiscardWaits(hand, melds, WinCheckerTestData.NoJoker);

        Assert.Equal([17], Ids(result[33]));
    }

    [Fact]
    public void IsAnyTileWait_WithKongAndSingleJoker_ReturnsTrueFor33Waits()
    {
        // 3 组面子（含 1 组 1万 暗杠占满 4 张）+ 1 组 123筒 + 1 组 456筒 + 1 张红中鬼牌 = 折算 13 张，摸任意可摸牌种（33 种）均成胡。
        List<Meld> melds =
        [
            new Meld(MeldKind.KongConcealed, [RulesTestData.Physical(0, 0), RulesTestData.Physical(0, 1), RulesTestData.Physical(0, 2), RulesTestData.Physical(0, 3)], false, Meld.NoTargetSeat),
            WinCheckerTestData.Pong(9),
            WinCheckerTestData.Pong(18),
        ];
        List<Tile> hand = WinCheckerTestData.Hand(1, 2, 3, WinCheckerTestData.JokerTypeId);

        IReadOnlyList<TileType> waits = _analyzer.GetWaits(hand, melds, WinCheckerTestData.Joker);

        Assert.Equal(33, waits.Count);
        Assert.True(TenpaiAnalyzer.IsAnyTileWait(hand, melds, waits));
    }

    [Fact]
    public void IsAnyTileWaitAfterDiscard_DetectsAnyTileAndRejectsPartialWait()
    {
        List<Meld> melds =
        [
            new Meld(MeldKind.KongConcealed, [RulesTestData.Physical(0, 0), RulesTestData.Physical(0, 1), RulesTestData.Physical(0, 2), RulesTestData.Physical(0, 3)], false, Meld.NoTargetSeat),
            WinCheckerTestData.Pong(9),
            WinCheckerTestData.Pong(18),
        ];
        List<Tile> hand = WinCheckerTestData.Hand(1, 2, 3, WinCheckerTestData.JokerTypeId, 33);

        IReadOnlyDictionary<ushort, IReadOnlyList<TileType>> discardWaits =
            _analyzer.GetDiscardWaits(hand, melds, WinCheckerTestData.Joker);

        Assert.True(TenpaiAnalyzer.IsAnyTileWaitAfterDiscard(hand, melds, 33, discardWaits[33]));
        Assert.False(TenpaiAnalyzer.IsAnyTileWaitAfterDiscard(hand, melds, 33, [RulesTestData.TypeOf(1)]));
    }
}