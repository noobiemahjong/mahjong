using Mahjong.Core.Rules;
using Xunit;

namespace Mahjong.Tests.Rules;

/// <summary>VisibleTileCounter 契约（C3）：总数 4 减可见张数，下限 0；汇总口径由调用方按「手牌 + 全部副露 + 全部弃牌」累加。</summary>
public sealed class VisibleTileCounterTests
{
    [Fact]
    public void Remaining_NothingVisible_IsFourEach()
    {
        int[] remaining = VisibleTileCounter.Remaining(new int[34]);

        Assert.Equal(34, remaining.Length);
        Assert.All(remaining, value => Assert.Equal(4, value));
    }

    [Theory]
    [InlineData(1, 3)]
    [InlineData(3, 1)]
    [InlineData(4, 0)]
    [InlineData(5, 0)]
    [InlineData(9, 0)]
    public void Remaining_SubtractsVisible_AndClampsAtZero(int visible, int expected)
    {
        int[] counts = new int[34];
        counts[7] = visible;

        Assert.Equal(expected, VisibleTileCounter.Remaining(counts)[7]);
    }

    [Fact]
    public void Remaining_ShortInput_TreatsMissingAsZero()
    {
        int[] remaining = VisibleTileCounter.Remaining([1, 2]);

        Assert.Equal([3, 2, 4], remaining.Take(3).ToArray());
    }

    [Fact]
    public void Remaining_NullThrows() =>
        Assert.Throws<ArgumentNullException>(() => VisibleTileCounter.Remaining(null!));

    [Fact]
    public void Add_AccumulatesHandMeldsAndDiscards_ExposedConcealedKongCountsFour()
    {
        int[] counts = new int[34];
        // 己方手牌 2 张 5万，他家暗杠 5万 已知 4 张语义不会与手牌重叠；这里用不同牌种检验逐类累加。
        VisibleTileCounter.Add(counts, 4);
        VisibleTileCounter.Add(counts, 4);
        for (int copy = 0; copy < 4; copy++)
        {
            VisibleTileCounter.Add(counts, 20);
        }

        VisibleTileCounter.Add(counts, 33);

        int[] remaining = VisibleTileCounter.Remaining(counts);
        Assert.Equal(2, remaining[4]);
        Assert.Equal(0, remaining[20]);
        Assert.Equal(3, remaining[33]);
    }

    [Fact]
    public void Add_OutOfRangeTypeIsIgnored()
    {
        int[] counts = new int[34];

        VisibleTileCounter.Add(counts, 34);
        VisibleTileCounter.Add(counts, ushort.MaxValue);

        Assert.All(counts, value => Assert.Equal(0, value));
    }

    [Fact]
    public void GameState_ClaimedDiscardsAreNotDoubleCounted_AndConcealedKongCountsFour()
    {
        // - 座 0 手牌有 type 0 (copy 0) 与 type 6 (copy 0)
        // - 座 1 弃 type 0 (copy 1)，座 2 用手中 type 0 (copy 2, 3) 碰走（共 3 张在副露，弃牌被移走）
        // - 座 3 暗杠 type 10 (copy 0..3)（共 4 张在副露）
        // - 座 2 弃 type 11 (copy 0)，座 1 用 type 11 (copy 1,2,3) 明杠走（共 4 张在副露，弃牌被移走）
        // - 座 1 碰 type 12 (copy 0,1,2) 后用手中 type 12 (copy 3) 补杠（共 4 张在副露）
        var state = new GameState();
        RulesTestData.Fill(state.Players[0], RulesTestData.Physical(0, 0), RulesTestData.Physical(6, 0));
        RulesTestData.Fill(state.Players[1], RulesTestData.Physical(0, 1), RulesTestData.Physical(11, 1), RulesTestData.Physical(11, 2), RulesTestData.Physical(11, 3), RulesTestData.Physical(12, 0), RulesTestData.Physical(12, 1), RulesTestData.Physical(12, 3));
        RulesTestData.Fill(state.Players[2], RulesTestData.Physical(0, 2), RulesTestData.Physical(0, 3), RulesTestData.Physical(11, 0), RulesTestData.Physical(12, 2));
        RulesTestData.Fill(state.Players[3], RulesTestData.Copies(10));

        // 座 1 弃 0(copy 1)，座 2 碰 0；座 2 弃 11(copy 0)，座 1 明杠 11；座 2 弃 12(copy 2)，座 1 碰并补杠 12；座 3 暗杠 10
        state.Discard(1, 0);
        state.DeclareMeld(2, MeldKind.Pong, [0, 1], targetSeat: 1, targetDiscardSlot: 0);
        state.Discard(2, 0);
        state.DeclareMeld(1, MeldKind.KongExposed, [0, 1, 2], targetSeat: 2, targetDiscardSlot: 0);
        state.Discard(2, 0);
        state.DeclareMeld(1, MeldKind.Pong, [0, 1], targetSeat: 2, targetDiscardSlot: 0);
        state.DeclareMeld(1, MeldKind.KongSupplement, [0], Meld.NoTargetSeat);
        state.DeclareMeld(3, MeldKind.KongConcealed, [0, 1, 2, 3], Meld.NoTargetSeat);

        // 被碰/杠走的弃牌已从弃牌区移出
        Assert.Empty(state.Players[1].Discards.Items);
        Assert.Empty(state.Players[2].Discards.Items);

        int[] visible = new int[VisibleTileCounter.TileTypeCount];
        foreach (Tile tile in state.Players[0].Hand.Items)
        {
            VisibleTileCounter.Add(visible, tile.Type.Id);
        }

        foreach (PlayerState player in state.Players)
        {
            foreach (Meld meld in player.Melds)
            {
                foreach (Tile tile in meld.Tiles)
                {
                    VisibleTileCounter.Add(visible, tile.Type.Id);
                }
            }

            foreach (Tile tile in player.Discards.Items)
            {
                VisibleTileCounter.Add(visible, tile.Type.Id);
            }
        }

        int[] remaining = VisibleTileCounter.Remaining(visible);
        Assert.Equal(4, visible[0]); // 己方 1 张 + 碰 3 张，弃牌不重复
        Assert.Equal(0, remaining[0]);
        Assert.Equal(1, visible[6]);
        Assert.Equal(3, remaining[6]);
        Assert.Equal(4, visible[10]); // 他家暗杠 4 张
        Assert.Equal(0, remaining[10]);
        Assert.Equal(4, visible[11]); // 明杠 4 张，被杠弃牌不重复
        Assert.Equal(0, remaining[11]);
        Assert.Equal(4, visible[12]); // 补杠 4 张，被碰弃牌不重复
        Assert.Equal(0, remaining[12]);
    }
}