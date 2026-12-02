using Mahjong.Core.Rules;
using Xunit;

namespace Mahjong.Tests.Rules;

/// <summary>
/// GameState.DealUnknown 与各区域就地揭示入口契约（M2.6 T-1 C5）：
/// DealUnknown 与 Deal 产出的手牌数（13）、牌墙余牌（84）、庄家与 CurrentSeat 完全一致，不动分数与局号；
/// RevealWallHead/RevealWallTail/RevealHandSlot/RevealRevealedSlot 遵循幂等与先判后改语义。
/// </summary>
public sealed class GameStateDealUnknownTests
{
    [Theory]
    [InlineData((byte)0)]
    [InlineData((byte)1)]
    [InlineData((byte)2)]
    [InlineData((byte)3)]
    public void DealUnknown_MatchesDealCountsBankerAndCurrentSeat(byte bankerSeat)
    {
        var authoritative = new GameState { RoundNo = 4 };
        var mirror = new GameState { RoundNo = 4 };
        for (byte s = 0; s < GameState.PlayerCount; s++)
        {
            short score = (short)((s + 1) * 10);
            authoritative.Players[s].Score = score;
            mirror.Players[s].Score = score;
        }

        authoritative.Deal(new Pcg32(99), bankerSeat);
        mirror.DealUnknown(bankerSeat);

        Assert.Equal(84, authoritative.Wall.Count);
        Assert.Equal(authoritative.Wall.Count, mirror.Wall.Count);
        Assert.Equal(authoritative.Revealed.Count, mirror.Revealed.Count);
        Assert.Equal(authoritative.CurrentSeat, mirror.CurrentSeat);
        Assert.Equal(bankerSeat, mirror.CurrentSeat);
        Assert.Equal(authoritative.RoundNo, mirror.RoundNo);

        Assert.All(mirror.Wall.Items, tile =>
        {
            Assert.True(tile.IsUnknown);
            Assert.Equal(TileType.Unknown, tile.Type);
        });

        for (byte seat = 0; seat < GameState.PlayerCount; seat++)
        {
            PlayerState authPlayer = authoritative.Players[seat];
            PlayerState mirPlayer = mirror.Players[seat];

            Assert.Equal(13, authPlayer.Hand.Count);
            Assert.Equal(authPlayer.Hand.Count, mirPlayer.Hand.Count);
            Assert.Equal(authPlayer.IsBanker, mirPlayer.IsBanker);
            Assert.Equal(authPlayer.Score, mirPlayer.Score);
            Assert.Empty(mirPlayer.Melds);
            Assert.Empty(mirPlayer.Discards.Items);
            Assert.All(mirPlayer.Hand.Items, tile =>
            {
                Assert.True(tile.IsUnknown);
                Assert.Equal(TileType.Unknown, tile.Type);
            });
        }
    }

    [Fact]
    public void DealUnknown_ResetsPreviousRoundZonesWithoutTouchingScoresOrRoundNo()
    {
        var state = new GameState { RoundNo = 6 };
        state.Deal(new Pcg32(7), 0);
        state.Players[0].Score = 120;
        state.Players[1].Score = -40;
        state.TryRevealHorse(out _);
        state.Discard(0, 0);

        state.DealUnknown(2);

        Assert.Equal(6, state.RoundNo);
        Assert.Equal(120, state.Players[0].Score);
        Assert.Equal(-40, state.Players[1].Score);
        Assert.Equal(84, state.Wall.Count);
        Assert.Empty(state.Revealed.Items);
        Assert.Equal(2, state.CurrentSeat);
        Assert.False(state.Players[0].IsBanker);
        Assert.True(state.Players[2].IsBanker);
        Assert.All(state.Players, p =>
        {
            Assert.Equal(13, p.Hand.Count);
            Assert.Empty(p.Discards.Items);
            Assert.Empty(p.Melds);
        });
    }

    [Fact]
    public void DealUnknown_InvalidBankerSeatThrowsWithoutMutatingState()
    {
        var state = new GameState();
        state.Deal(new Pcg32(12), 1);
        string hashBefore = SkillTestData.Hash(state);

        Assert.Throws<ArgumentOutOfRangeException>(() => state.DealUnknown(4));
        Assert.Throws<ArgumentOutOfRangeException>(() => state.DealUnknown(255));

        Assert.Equal(hashBefore, SkillTestData.Hash(state));
    }

    [Fact]
    public void RevealHelpers_WorkIdempotentlyAcrossWallHandAndRevealed()
    {
        var state = new GameState();
        state.DealUnknown(0);

        Tile headTile = RulesTestData.FromId(1);
        Tile tailTile = RulesTestData.FromId(136);
        Tile handTile = RulesTestData.FromId(45);
        Tile horseTile = RulesTestData.FromId(88);

        state.RevealWallHead(headTile);
        state.RevealWallHead(headTile); // 幂等
        Assert.Equal(headTile, state.Wall[0]);

        state.RevealWallTail(tailTile);
        state.RevealWallTail(tailTile); // 幂等
        Assert.Equal(tailTile, state.Wall[state.Wall.Count - 1]);

        state.RevealHandSlot(2, 5, handTile);
        state.RevealHandSlot(2, 5, handTile); // 幂等
        Assert.Equal(handTile, state.Players[2].Hand[5]);

        // 翻马取出一张未知牌后就地揭示。
        Assert.True(state.TryRevealHorse(out Tile drawnHead));
        Assert.Equal(headTile, drawnHead);
        Assert.True(state.TryRevealHorse(out Tile unknownHorse));
        Assert.True(unknownHorse.IsUnknown);
        state.RevealRevealedSlot(1, horseTile);
        state.RevealRevealedSlot(1, horseTile); // 幂等
        Assert.Equal(horseTile, state.Revealed[1]);

        // 越界座位与空墙揭示必须抛错。
        Assert.Throws<ArgumentOutOfRangeException>(() => state.RevealHandSlot(4, 0, RulesTestData.FromId(2)));
        state.Wall.Clear();
        Assert.Throws<InvalidOperationException>(() => state.RevealWallHead(RulesTestData.FromId(2)));
        Assert.Throws<InvalidOperationException>(() => state.RevealWallTail(RulesTestData.FromId(2)));
    }
}
