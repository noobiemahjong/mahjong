using Mahjong.Core.Rules;
using Mahjong.Tests.Content.Tables;
using Xunit;

namespace Mahjong.Tests.Rules;

/// <summary>GetSevenPairsWinningTypes 契约（C5）：非 13 张返回空、鬼牌只补位、同牌种第 5 张排除，并与 IsSevenPairs 交叉一致。</summary>
[Collection("table-catalog")]
public sealed class SevenPairsWaitsTests
{
    private readonly WinChecker _checker;

    public SevenPairsWaitsTests(TableCatalogFixture fixture)
    {
        ArgumentNullException.ThrowIfNull(fixture);
        _checker = new WinChecker(fixture.Catalog);
    }

    private static int[] Ids(IEnumerable<TileType> types) => types.Select(type => (int)type.Id).ToArray();

    [Fact]
    public void NullHand_Throws() =>
        Assert.Throws<ArgumentNullException>(() => _checker.GetSevenPairsWinningTypes(null!, default));

    [Theory]
    [InlineData(0)]
    [InlineData(12)]
    [InlineData(14)]
    public void NonThirteen_ReturnsEmpty(int count)
    {
        List<Tile> hand = WinCheckerTestData.Hand(Enumerable.Range(0, count).Select(i => i % 17).ToArray());

        Assert.Empty(_checker.GetSevenPairsWinningTypes(hand, WinCheckerTestData.NoJoker));
    }

    [Fact]
    public void SixPairsPlusSingle_WaitsForSingle()
    {
        List<Tile> hand = WinCheckerTestData.Hand(0, 0, 1, 1, 2, 2, 3, 3, 4, 4, 5, 5, 6);

        Assert.Equal([6], Ids(_checker.GetSevenPairsWinningTypes(hand, WinCheckerTestData.NoJoker)));
    }

    [Fact]
    public void JokerOnlyFillsIn_AndJokerTypeIsCandidate()
    {
        List<Tile> hand = WinCheckerTestData.Hand(0, 0, 1, 1, 2, 2, 3, 3, 4, 4, 5, 6, WinCheckerTestData.JokerTypeId);

        Assert.Equal(
            [5, 6, WinCheckerTestData.JokerTypeId],
            Ids(_checker.GetSevenPairsWinningTypes(hand, WinCheckerTestData.Joker)));
        Assert.Empty(_checker.GetSevenPairsWinningTypes(hand, WinCheckerTestData.NoJoker));
    }

    [Fact]
    public void FifthCopyOfSameType_IsExcluded()
    {
        List<Tile> hand = WinCheckerTestData.Hand(0, 0, 0, 0, 1, 1, 2, 2, 3, 3, 4, 4, WinCheckerTestData.JokerTypeId);

        IReadOnlyList<TileType> waits = _checker.GetSevenPairsWinningTypes(hand, WinCheckerTestData.Joker);

        Assert.DoesNotContain(0, Ids(waits));
        Assert.Contains(1, Ids(waits));
        Assert.Equal(33, waits.Count);
    }

    [Fact]
    public void ReturnsSortedDistinct_AndMatchesIsSevenPairsBruteForce()
    {
        int[][] hands =
        [
            [0, 0, 1, 1, 2, 2, 3, 3, 4, 4, 5, 5, 6],
            [0, 0, 0, 0, 1, 1, 2, 2, 3, 3, 4, 4, 31],
            [0, 0, 1, 1, 2, 2, 3, 3, 4, 4, 5, 6, 31],
            [31, 31, 0, 0, 1, 1, 2, 2, 3, 3, 4, 5, 6],
        ];
        foreach (TileType joker in new[] { WinCheckerTestData.NoJoker, WinCheckerTestData.Joker })
        {
            foreach (int[] typeIds in hands)
            {
                List<Tile> hand = WinCheckerTestData.Hand(typeIds);
                var expected = new List<int>();
                for (int typeId = 0; typeId < 34; typeId++)
                {
                    if (typeIds.Count(id => id == typeId) >= 4)
                    {
                        continue;
                    }

                    List<Tile> full = [.. hand, RulesTestData.Physical(typeId, 3)];
                    if (_checker.IsSevenPairs(full, joker))
                    {
                        expected.Add(typeId);
                    }
                }

                Assert.Equal(expected, Ids(_checker.GetSevenPairsWinningTypes(hand, joker)));
            }
        }
    }

    [Fact]
    public void DoesNotMutateInput()
    {
        List<Tile> hand = WinCheckerTestData.Hand(0, 0, 1, 1, 2, 2, 3, 3, 4, 4, 5, 5, 6);
        ushort[] before = hand.Select(tile => tile.Id).ToArray();

        _ = _checker.GetSevenPairsWinningTypes(hand, WinCheckerTestData.NoJoker);

        Assert.Equal(before, hand.Select(tile => tile.Id).ToArray());
    }
}