using Mahjong.Core.Rules;
using Xunit;

namespace Mahjong.Tests.Rules;

/// <summary>
/// 未知牌哨兵与 TileZone 揭示/不变式契约（M2.6 T-1 C1–C4）：
/// TileType.Unknown.Id == 0xFFFF、Tile.Unknown.Type == TileType.Unknown；
/// TileZone 在任意 Append/RevealAt/RemoveAt/Remove/Clear 序列后恒满足 _ids == 非 Unknown 集合；
/// RevealAt 同 ID 幂等，其余异常先判后改原子不变；Remove/IndexOf 对未知牌抛 ArgumentException。
/// </summary>
public sealed class TileZoneUnknownTests
{
    private static readonly ZoneId HandZone = new(1, ZoneKind.Hand);

    [Fact]
    public void UnknownSentinels_HaveExpectedIdsAndDoNotCollideWithOneCharacter()
    {
        Assert.Equal(ushort.MaxValue, TileType.UnknownId);
        Assert.Equal(0xFFFF, TileType.Unknown.Id);
        Assert.Equal((SuitType)0, TileType.Unknown.Suit);
        Assert.Equal(0, TileType.Unknown.Rank);
        Assert.NotEqual(RulesTestData.TypeOf(0), TileType.Unknown);
        Assert.NotEqual(default(TileType), TileType.Unknown);

        Assert.Equal(Tile.UnknownId, Tile.Unknown.Id);
        Assert.Equal(TileType.Unknown, Tile.Unknown.Type);
        Assert.True(Tile.Unknown.IsUnknown);
        Assert.False(RulesTestData.Physical(0, 0).IsUnknown);

        // VisibleTileCounter 忽略 UnknownId（>= 34），不污染合法牌种计数。
        int[] visible = new int[VisibleTileCounter.TileTypeCount];
        VisibleTileCounter.Add(visible, TileType.Unknown.Id);
        Assert.All(visible, count => Assert.Equal(0, count));
    }

    [Fact]
    public void Append_AllowsMultipleUnknownTilesAlongsideRealTiles()
    {
        var zone = new TileZone(HandZone);

        zone.Append(Tile.Unknown);
        zone.Append(RulesTestData.FromId(1));
        zone.Append(Tile.Unknown);
        zone.Append(RulesTestData.FromId(2));
        zone.Append(Tile.Unknown);

        Assert.Equal(5, zone.Count);
        Assert.True(zone[0].IsUnknown);
        Assert.Equal(1, zone[1].Id);
        Assert.True(zone[2].IsUnknown);
        Assert.Equal(2, zone[3].Id);
        Assert.True(zone[4].IsUnknown);
    }

    [Fact]
    public void RevealAt_RevealsUnknownSlot_AndIsIdempotentForSameId()
    {
        var zone = new TileZone(HandZone);
        zone.Append(Tile.Unknown);
        zone.Append(Tile.Unknown);
        Tile tileA = RulesTestData.FromId(15);
        Tile tileB = RulesTestData.FromId(28);

        zone.RevealAt(0, tileA);
        Assert.Equal(tileA, zone[0]);
        Assert.Equal(0, zone.IndexOf(tileA));
        Assert.True(zone[1].IsUnknown);

        // 同 ID 真牌再次 RevealAt 幂等放行。
        zone.RevealAt(0, tileA);
        Assert.Equal(tileA, zone[0]);
        Assert.Equal(2, zone.Count);

        zone.RevealAt(1, tileB);
        Assert.Equal(tileB, zone[1]);
        Assert.Equal(1, zone.IndexOf(tileB));
    }

    [Fact]
    public void RevealAt_InvalidInputsThrowAtomicallyWithoutMutatingZone()
    {
        var zone = new TileZone(HandZone);
        Tile tileA = RulesTestData.FromId(10);
        Tile tileB = RulesTestData.FromId(20);
        zone.Append(tileA);
        zone.Append(Tile.Unknown);

        // 1. 越界槽位
        Assert.Throws<InvalidOperationException>(() => zone.RevealAt(-1, tileB));
        Assert.Throws<InvalidOperationException>(() => zone.RevealAt(2, tileB));

        // 2. 未知目标牌
        Assert.Throws<ArgumentException>(() => zone.RevealAt(1, Tile.Unknown));
        Assert.Throws<ArgumentException>(() => zone.RevealAt(1, default));

        // 3. 已揭示槽位传入不同真牌
        Assert.Throws<InvalidOperationException>(() => zone.RevealAt(0, tileB));

        // 4. 未知槽位揭示为同区已存在的真牌 ID
        Assert.Throws<InvalidOperationException>(() => zone.RevealAt(1, tileA));

        // 上述失败均不得改变原状态
        Assert.Equal(2, zone.Count);
        Assert.Equal(tileA, zone[0]);
        Assert.True(zone[1].IsUnknown);

        // 仍可正常揭示为不冲突的真牌
        zone.RevealAt(1, tileB);
        Assert.Equal(tileB, zone[1]);
    }

    [Fact]
    public void RemoveAndIndexOf_RejectUnknownTileWithArgumentException()
    {
        var zone = new TileZone(HandZone);
        zone.Append(Tile.Unknown);
        zone.Append(RulesTestData.FromId(5));

        Assert.Throws<ArgumentException>(() => zone.Remove(Tile.Unknown));
        Assert.Throws<ArgumentException>(() => zone.Remove(default));
        Assert.Throws<ArgumentException>(() => zone.IndexOf(Tile.Unknown));
        Assert.Throws<ArgumentException>(() => zone.IndexOf(default));

        // 异常后区域不变，未知牌只能按槽位 RemoveAt 移除。
        Assert.Equal(2, zone.Count);
        Tile removed = zone.RemoveAt(0);
        Assert.True(removed.IsUnknown);
        Assert.Equal(1, zone.Count);
        Assert.Equal(5, zone[0].Id);
    }

    [Theory]
    [InlineData(1u)]
    [InlineData(42u)]
    [InlineData(20261201u)]
    public void RandomOperationSequence_MaintainsIdsInvariantAtEveryStep(uint seed)
    {
        var rng = new Pcg32(seed);
        var zone = new TileZone(HandZone);
        var model = new List<Tile>();
        var modelRealIds = new HashSet<ushort>();

        for (int step = 0; step < 600; step++)
        {
            uint op = rng.NextUInt() % 6;
            switch (op)
            {
                case 0: // Append Unknown
                    zone.Append(Tile.Unknown);
                    model.Add(Tile.Unknown);
                    break;

                case 1: // Append Real
                {
                    ushort id = (ushort)((rng.NextUInt() % RulesTestData.PhysicalTileCount) + 1);
                    Tile tile = RulesTestData.FromId(id);
                    if (modelRealIds.Contains(id))
                    {
                        Assert.Throws<InvalidOperationException>(() => zone.Append(tile));
                    }
                    else
                    {
                        zone.Append(tile);
                        model.Add(tile);
                        modelRealIds.Add(id);
                    }

                    break;
                }

                case 2: // RevealAt
                {
                    if (model.Count == 0)
                    {
                        Assert.Throws<InvalidOperationException>(() => zone.RevealAt(0, RulesTestData.FromId(1)));
                        break;
                    }

                    int slot = (int)(rng.NextUInt() % (uint)model.Count);
                    ushort id = (ushort)((rng.NextUInt() % RulesTestData.PhysicalTileCount) + 1);
                    Tile target = RulesTestData.FromId(id);
                    Tile current = model[slot];

                    if (!current.IsUnknown)
                    {
                        if (current.Id == target.Id)
                        {
                            zone.RevealAt(slot, target);
                        }
                        else
                        {
                            Assert.Throws<InvalidOperationException>(() => zone.RevealAt(slot, target));
                        }
                    }
                    else if (modelRealIds.Contains(id))
                    {
                        Assert.Throws<InvalidOperationException>(() => zone.RevealAt(slot, target));
                    }
                    else
                    {
                        zone.RevealAt(slot, target);
                        model[slot] = target;
                        modelRealIds.Add(id);
                    }

                    break;
                }

                case 3: // RemoveAt
                {
                    if (model.Count == 0)
                    {
                        Assert.Throws<InvalidOperationException>(() => zone.RemoveAt(0));
                        break;
                    }

                    int slot = (int)(rng.NextUInt() % (uint)model.Count);
                    Tile removed = zone.RemoveAt(slot);
                    Tile expected = model[slot];
                    model.RemoveAt(slot);
                    if (!expected.IsUnknown)
                    {
                        modelRealIds.Remove(expected.Id);
                    }

                    Assert.Equal(expected.Id, removed.Id);
                    Assert.Equal(expected.Type, removed.Type);
                    break;
                }

                case 4: // Remove Real
                {
                    ushort id = (ushort)((rng.NextUInt() % RulesTestData.PhysicalTileCount) + 1);
                    Tile tile = RulesTestData.FromId(id);
                    bool actual = zone.Remove(tile);
                    bool expected = modelRealIds.Remove(id);
                    if (expected)
                    {
                        int idx = model.IndexOf(tile);
                        Assert.True(idx >= 0);
                        model.RemoveAt(idx);
                    }

                    Assert.Equal(expected, actual);
                    break;
                }

                default: // Periodic Clear (low probability)
                    if (rng.NextUInt() % 20 == 0)
                    {
                        zone.Clear();
                        model.Clear();
                        modelRealIds.Clear();
                    }

                    break;
            }

            AssertZoneMatchesModel(zone, model, modelRealIds);
        }
    }

    private static void AssertZoneMatchesModel(TileZone zone, List<Tile> model, HashSet<ushort> modelRealIds)
    {
        Assert.Equal(model.Count, zone.Count);
        for (int i = 0; i < model.Count; i++)
        {
            Assert.Equal(model[i].Id, zone[i].Id);
            Assert.Equal(model[i].Type, zone[i].Type);
        }

        // 验证 _ids 不变式：集合内每个真牌都可按值定位且重复 Append 必抛错；集合外抽样真牌不在区且可安全探测。
        foreach (ushort id in modelRealIds)
        {
            Tile tile = RulesTestData.FromId(id);
            int idx = zone.IndexOf(tile);
            Assert.True(idx >= 0);
            Assert.Equal(id, zone[idx].Id);
            Assert.Throws<InvalidOperationException>(() => zone.Append(tile));
        }

        for (ushort id = 1; id <= RulesTestData.PhysicalTileCount; id++)
        {
            if (!modelRealIds.Contains(id))
            {
                Assert.Equal(-1, zone.IndexOf(RulesTestData.FromId(id)));
                break;
            }
        }
    }
}
