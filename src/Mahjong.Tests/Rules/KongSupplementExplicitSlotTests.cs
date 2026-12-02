using Mahjong.Core.Rules;
using Xunit;

namespace Mahjong.Tests.Rules;

/// <summary>
/// 未知占位免疫（C1）与 KongSkill.CommitSupplementAt 显式补杠槽位契约（C6）：
/// 镜像 4 张占位牌不会被 KongSkill/PongSkill 误判为 1 万暗杠或碰；
/// 双碰可补杠手牌下按显式 handSlot 精准升级目标碰，不依赖 DrawnTile。
/// </summary>
public sealed class KongSupplementExplicitSlotTests
{
    private readonly KongSkill _kong = new(SkillTestData.Joker);
    private readonly PongSkill _pong = new(SkillTestData.Joker);

    [Fact]
    public void UnknownHandTiles_AreNeverMisidentifiedAsConcealedKongOrPong()
    {
        var state = new GameState();
        state.DealUnknown(0);
        // 额外摸一张构成 14 张全未知手牌
        state.DrawFromWall(0);
        Assert.Equal(14, state.Players[0].Hand.Count);

        // 即使手牌全为 Tile.Unknown（含 >=4 张占位），无鬼与有鬼下都不应被判为暗杠。
        var noJokerKong = new KongSkill();
        Assert.False(noJokerKong.Validate(SkillTestData.Context(state, 0)));
        Assert.False(_kong.Validate(SkillTestData.Context(state, 0)));

        // 若他家打出一张 1 万（Type.Id == 0），镜像手牌中的未知占位牌也不应被 FindHandSlots 匹配为 1 万。
        Tile oneChar = RulesTestData.Physical(0, 0);
        SkillTestData.FillDiscards(state, 1, oneChar);
        Assert.False(_pong.Validate(SkillTestData.Context(state, 0, targetCard: oneChar, targetSeat: 1)));
        Assert.False(_kong.Validate(SkillTestData.Context(state, 0, targetCard: oneChar, targetSeat: 1)));
    }

    [Fact]
    public void CommitSupplementAt_WithTwoEligiblePongs_UpgradesExplicitSlotNotFirstSlot()
    {
        // 双碰可补杠场景：既有 2 万碰（type 1）又有 5 万碰（type 4）；
        // 手牌槽位 0 是第 4 张 2 万，槽位 4 是第 4 张 5 万。
        // 显式指定槽位 4 必须升级 5 万碰，而不是退回槽位 0 的 2 万碰。
        GameState state = BuildDoublePongSupplementState(out Tile fourthTwoChar, out Tile fourthFiveChar, out Tile tailTile);
        PlayerState player = state.Players[0];

        Assert.Equal(fourthTwoChar, player.Hand[0]);
        Assert.Equal(fourthFiveChar, player.Hand[4]);

        _kong.CommitSupplementAt(state, player, handSlot: 4);

        Assert.Equal(MeldKind.Pong, player.Melds[0].Kind);
        Assert.Equal(3, player.Melds[0].Tiles.Count);

        Assert.Equal(MeldKind.KongSupplement, player.Melds[1].Kind);
        Assert.Equal(4, player.Melds[1].Tiles.Count);
        Assert.Equal(fourthFiveChar, player.Melds[1].Tiles[3]);

        // 手牌移除槽位 4 并从牌墙尾补 1 张，槽位 0 的 2 万仍在手中。
        Assert.Equal(fourthTwoChar, player.Hand[0]);
        Assert.Equal(tailTile, player.Hand[player.Hand.Count - 1]);
        Assert.Equal(0, state.CurrentSeat);
    }

    [Fact]
    public void CommitSupplementAt_WithTwoEligiblePongs_CanAlsoUpgradeFirstPong()
    {
        GameState state = BuildDoublePongSupplementState(out Tile fourthTwoChar, out Tile fourthFiveChar, out Tile tailTile);
        PlayerState player = state.Players[0];

        _kong.CommitSupplementAt(state, player, handSlot: 0);

        Assert.Equal(MeldKind.KongSupplement, player.Melds[0].Kind);
        Assert.Equal(4, player.Melds[0].Tiles.Count);
        Assert.Equal(fourthTwoChar, player.Melds[0].Tiles[3]);

        Assert.Equal(MeldKind.Pong, player.Melds[1].Kind);
        Assert.Equal(3, player.Melds[1].Tiles.Count);
        Assert.Contains(fourthFiveChar, player.Hand.Items);
        Assert.Equal(tailTile, player.Hand[player.Hand.Count - 1]);
    }

    [Fact]
    public void CommitSupplementAt_WorksOnMirrorHandContainingOtherUnknownSlots()
    {
        // 非本座镜像手牌中其余槽位仍为 Tile.Unknown，只揭示了补杠目标槽位 3。
        GameState state = SkillTestData.NewState();
        PlayerState player = state.Players[1];
        player.Melds.Add(PongMeld(1, targetSeat: 0));
        player.Melds.Add(PongMeld(4, targetSeat: 2));

        Tile fourthFiveChar = SkillTestData.T(4, 3);
        SkillTestData.FillHand(state, 1, Tile.Unknown, Tile.Unknown, Tile.Unknown, fourthFiveChar, Tile.Unknown, Tile.Unknown, Tile.Unknown, Tile.Unknown);
        SkillTestData.FillWall(state, Tile.Unknown, Tile.Unknown);

        _kong.CommitSupplementAt(state, player, handSlot: 3);

        Assert.Equal(MeldKind.Pong, player.Melds[0].Kind);
        Assert.Equal(MeldKind.KongSupplement, player.Melds[1].Kind);
        Assert.Equal(fourthFiveChar, player.Melds[1].Tiles[3]);
        Assert.Equal(1, state.Wall.Count);
        Assert.Equal(1, state.CurrentSeat);
    }

    [Fact]
    public void CommitSupplementAt_InvalidPreconditionsThrowAtomicallyWithoutMutatingState()
    {
        GameState state = BuildDoublePongSupplementState(out _, out _, out _);
        PlayerState player = state.Players[0];
        // 再放一张未知牌和一张鬼牌用于负向测试
        player.Hand.Append(Tile.Unknown);
        int unknownSlot = player.Hand.Count - 1;
        player.Hand.Append(SkillTestData.T(SkillTestData.JokerTypeId, 0));
        int jokerSlot = player.Hand.Count - 1;

        string snapshotBefore = SkillTestData.Snapshot(state);
        string hashBefore = SkillTestData.Hash(state);

        Assert.Throws<ArgumentNullException>(() => _kong.CommitSupplementAt(null!, player, 0));
        Assert.Throws<ArgumentNullException>(() => _kong.CommitSupplementAt(state, null!, 0));
        Assert.Throws<InvalidOperationException>(() => _kong.CommitSupplementAt(state, new PlayerState(0), 0));
        Assert.Throws<InvalidOperationException>(() => _kong.CommitSupplementAt(state, player, -1));
        Assert.Throws<InvalidOperationException>(() => _kong.CommitSupplementAt(state, player, player.Hand.Count));
        Assert.Throws<InvalidOperationException>(() => _kong.CommitSupplementAt(state, player, unknownSlot));
        Assert.Throws<InvalidOperationException>(() => _kong.CommitSupplementAt(state, player, jokerSlot));
        // 槽位 1 是普通填充牌，无对应碰
        Assert.Throws<InvalidOperationException>(() => _kong.CommitSupplementAt(state, player, 1));

        Assert.Equal(snapshotBefore, SkillTestData.Snapshot(state));
        Assert.Equal(hashBefore, SkillTestData.Hash(state));

        // 牌墙为空时也必须原子失败
        state.Wall.Clear();
        string emptyWallHash = SkillTestData.Hash(state);
        Assert.Throws<InvalidOperationException>(() => _kong.CommitSupplementAt(state, player, 0));
        Assert.Equal(emptyWallHash, SkillTestData.Hash(state));
    }

    private static GameState BuildDoublePongSupplementState(
        out Tile fourthTwoChar,
        out Tile fourthFiveChar,
        out Tile tailTile)
    {
        GameState state = SkillTestData.NewState();
        PlayerState player = state.Players[0];
        player.Melds.Add(PongMeld(1, targetSeat: 1));
        player.Melds.Add(PongMeld(4, targetSeat: 2));

        fourthTwoChar = SkillTestData.T(1, 3);
        fourthFiveChar = SkillTestData.T(4, 3);
        tailTile = SkillTestData.T(33, 0);

        SkillTestData.FillHand(
            state,
            0,
            fourthTwoChar,
            SkillTestData.T(18, 0),
            SkillTestData.T(19, 0),
            SkillTestData.T(20, 0),
            fourthFiveChar,
            SkillTestData.T(21, 0),
            SkillTestData.T(22, 0),
            SkillTestData.T(23, 0));
        SkillTestData.FillWall(state, SkillTestData.T(32, 0), tailTile);
        state.CurrentSeat = 2;
        return state;
    }

    private static Meld PongMeld(int typeId, byte targetSeat) =>
        new(MeldKind.Pong, RulesTestData.Copies(typeId).Take(3).ToArray(), opened: true, targetSeat: targetSeat);
}
