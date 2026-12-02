using Mahjong.Core.Flow;
using Mahjong.Core.Rules;
using Mahjong.Tests.Rules;
using Xunit;

namespace Mahjong.Tests.Flow;

/// <summary>
/// StateHash.ComputePublicView 契约（M2.6 T-1 C8）：
/// 牌墙仅编码 Wall.Count；非本座手牌仅编码 Hand.Count（不编码占位/真牌区别）；
/// 公开区与标量全量编码；权威全真牌局面与镜像占位局面在同一 viewerSeat（0–3 与 255）下逐字节一致。
/// </summary>
public sealed class PublicViewHashTests
{
    [Fact]
    public void ComputePublicView_ValidatesArguments()
    {
        var state = new GameState();

        Assert.Throws<ArgumentNullException>(() => StateHash.ComputePublicView(null!, 0));
        Assert.Throws<ArgumentOutOfRangeException>(() => StateHash.ComputePublicView(state, 4));
        Assert.Throws<ArgumentOutOfRangeException>(() => StateHash.ComputePublicView(state, 100));
        Assert.Throws<ArgumentOutOfRangeException>(() => StateHash.ComputePublicView(state, 254));
    }

    [Theory]
    [InlineData((byte)0)]
    [InlineData((byte)1)]
    [InlineData((byte)2)]
    [InlineData((byte)3)]
    [InlineData(ZoneId.PublicSeat)]
    public void ComputePublicView_AuthoritativeAndMirrorStatesMatchByteForByte(byte viewerSeat)
    {
        GameState authoritative = BuildRichAuthoritativeState();
        GameState mirror = BuildMirrorStateFrom(authoritative, viewerSeat);

        // 权威与镜像的 Compute（全量含牌墙与他家真牌）一定不同。
        Assert.NotEqual(StateHash.Compute(authoritative), StateHash.Compute(mirror));

        string authHash = StateHash.ComputePublicView(authoritative, viewerSeat);
        string mirrorHash = StateHash.ComputePublicView(mirror, viewerSeat);

        Assert.Equal(64, authHash.Length);
        Assert.Equal(authHash.ToLowerInvariant(), authHash);
        Assert.Equal(authHash, mirrorHash);
    }

    [Fact]
    public void ComputePublicView_IgnoresWallOrderButSensitiveToWallCount()
    {
        var stateA = new GameState();
        stateA.Wall.Append(RulesTestData.FromId(1));
        stateA.Wall.Append(RulesTestData.FromId(2));

        var stateB = new GameState();
        stateB.Wall.Append(RulesTestData.FromId(99));
        stateB.Wall.Append(RulesTestData.FromId(100));

        var stateUnknownWall = new GameState();
        stateUnknownWall.Wall.Append(Tile.Unknown);
        stateUnknownWall.Wall.Append(Tile.Unknown);

        Assert.Equal(StateHash.ComputePublicView(stateA, 0), StateHash.ComputePublicView(stateB, 0));
        Assert.Equal(StateHash.ComputePublicView(stateA, 0), StateHash.ComputePublicView(stateUnknownWall, 0));
        Assert.Equal(StateHash.ComputePublicView(stateA, 255), StateHash.ComputePublicView(stateUnknownWall, 255));

        stateUnknownWall.Wall.Append(Tile.Unknown);
        Assert.NotEqual(StateHash.ComputePublicView(stateA, 0), StateHash.ComputePublicView(stateUnknownWall, 0));
        Assert.NotEqual(StateHash.ComputePublicView(stateA, 255), StateHash.ComputePublicView(stateUnknownWall, 255));
    }

    [Fact]
    public void ComputePublicView_IgnoresOtherSeatsHandIdentitiesButSensitiveToOwnHandAndOtherHandCounts()
    {
        var baseState = new GameState();
        baseState.Players[0].Hand.Append(RulesTestData.FromId(1));
        baseState.Players[1].Hand.Append(RulesTestData.FromId(2));

        var otherRealTile = new GameState();
        otherRealTile.Players[0].Hand.Append(RulesTestData.FromId(1));
        otherRealTile.Players[1].Hand.Append(RulesTestData.FromId(50));

        var otherUnknownTile = new GameState();
        otherUnknownTile.Players[0].Hand.Append(RulesTestData.FromId(1));
        otherUnknownTile.Players[1].Hand.Append(Tile.Unknown);

        // 座位 0 视角下，座位 1 手牌无论真牌还是未知占位，只要张数相同即哈希一致。
        Assert.Equal(StateHash.ComputePublicView(baseState, 0), StateHash.ComputePublicView(otherRealTile, 0));
        Assert.Equal(StateHash.ComputePublicView(baseState, 0), StateHash.ComputePublicView(otherUnknownTile, 0));

        // 座位 1 视角与全景视角（255）下，座位 1 手牌变化必须导致哈希不同。
        Assert.NotEqual(StateHash.ComputePublicView(baseState, 1), StateHash.ComputePublicView(otherRealTile, 1));
        Assert.NotEqual(StateHash.ComputePublicView(baseState, 255), StateHash.ComputePublicView(otherRealTile, 255));

        // 座位 1 手牌张数变化时，座位 0 视角也必须感知。
        otherUnknownTile.Players[1].Hand.Append(Tile.Unknown);
        Assert.NotEqual(StateHash.ComputePublicView(baseState, 0), StateHash.ComputePublicView(otherUnknownTile, 0));
    }

    [Fact]
    public void ComputePublicView_IsSensitiveToAllPublicZonesAndScalars()
    {
        GameState baseline = BuildRichAuthoritativeState();
        string baseHash = StateHash.ComputePublicView(baseline, 0);

        GameState diffRevealed = BuildRichAuthoritativeState();
        diffRevealed.Revealed.Append(RulesTestData.FromId(120));
        Assert.NotEqual(baseHash, StateHash.ComputePublicView(diffRevealed, 0));

        GameState diffScore = BuildRichAuthoritativeState();
        diffScore.Players[2].Score += 1;
        Assert.NotEqual(baseHash, StateHash.ComputePublicView(diffScore, 0));

        GameState diffCurrentSeat = BuildRichAuthoritativeState();
        diffCurrentSeat.CurrentSeat = 2;
        Assert.NotEqual(baseHash, StateHash.ComputePublicView(diffCurrentSeat, 0));

        GameState diffRoundNo = BuildRichAuthoritativeState();
        diffRoundNo.RoundNo = 4;
        Assert.NotEqual(baseHash, StateHash.ComputePublicView(diffRoundNo, 0));

        GameState diffDiscard = BuildRichAuthoritativeState();
        diffDiscard.Discard(3, 0);
        Assert.NotEqual(baseHash, StateHash.ComputePublicView(diffDiscard, 0));
    }

    /// <summary>构造含发牌、摸打、公开副露、揭示区、分数与局号的权威全真牌局面。</summary>
    private static GameState BuildRichAuthoritativeState()
    {
        var state = new GameState { RoundNo = 3 };
        state.Deal(new Pcg32(2026), bankerSeat: 1);
        state.Players[0].Score = -20;
        state.Players[1].Score = 60;
        state.Players[2].Score = -10;
        state.Players[3].Score = -30;

        // 庄家摸 1 张后打 1 张
        state.DrawFromWall(1);
        state.Discard(1, 0);

        // 翻马进入公共揭示区
        state.TryRevealHorse(out _);

        state.CurrentSeat = 1;
        return state;
    }

    /// <summary>按 viewerSeat（0–3 或 255）由权威局面构造对应的镜像占位局面。</summary>
    private static GameState BuildMirrorStateFrom(GameState authoritative, byte viewerSeat)
    {
        var mirror = new GameState { RoundNo = authoritative.RoundNo };
        mirror.DealUnknown(bankerSeat: 1);
        for (byte seat = 0; seat < GameState.PlayerCount; seat++)
        {
            mirror.Players[seat].Score = authoritative.Players[seat].Score;
        }

        // 同步庄家摸牌与打牌（弃牌前揭示该弃牌身份）
        mirror.DrawFromWall(1);
        Tile discarded = authoritative.Players[1].Discards[0];
        mirror.RevealHandSlot(1, 0, discarded);
        mirror.Discard(1, 0);

        // 同步翻马并揭示公共马牌
        mirror.TryRevealHorse(out _);
        mirror.RevealRevealedSlot(0, authoritative.Revealed[0]);

        // 按视角揭示手牌：0–3 只揭示本座，255 揭示四家
        for (byte seat = 0; seat < GameState.PlayerCount; seat++)
        {
            if (viewerSeat == ZoneId.PublicSeat || seat == viewerSeat)
            {
                TileZone authHand = authoritative.Players[seat].Hand;
                for (int slot = 0; slot < authHand.Count; slot++)
                {
                    mirror.RevealHandSlot(seat, slot, authHand[slot]);
                }
            }
        }

        mirror.CurrentSeat = authoritative.CurrentSeat;
        return mirror;
    }
}
