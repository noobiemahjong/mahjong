namespace Mahjong.Core.Rules;

/// <summary>
/// 听牌分析：基于 <see cref="IWinChecker"/> 求「还差哪些牌种能胡」。
/// 纯函数式：无时钟、随机与跨调用状态，同输入同输出。理由见 .agents/notes 的听牌提示决策。
/// </summary>
public sealed class TenpaiAnalyzer
{
    private const int TileTypeCount = 34;
    private const int ReadyHandSize = 13;
    private const int DiscardHandSize = 14;
    private const int TilesPerMeld = 3;

    private readonly IWinChecker _wins;

    /// <summary>创建分析器。</summary>
    /// <param name="wins">胡牌判定器。</param>
    /// <exception cref="ArgumentNullException"><paramref name="wins"/> 为 null。</exception>
    public TenpaiAnalyzer(IWinChecker wins)
    {
        ArgumentNullException.ThrowIfNull(wins);
        _wins = wins;
    }

    /// <summary>
    /// 13 张折算手牌的听牌集合：常规胡、七对与十三幺的并集，按 <see cref="TileType.Id"/> 升序、不重复。
    /// 七对与十三幺仅在无副露且手牌恰 13 张时计算；折算张数不是 13 时返回空。
    /// </summary>
    /// <param name="hand">手牌；只读。</param>
    /// <param name="melds">副露；只读。</param>
    /// <param name="joker">鬼牌牌种；无鬼牌传 <c>default(TileType)</c>。</param>
    /// <param name="isTileTypeInPool">可选牌池过滤谓词；非空时剔除不在当前牌池内的牌种。</param>
    /// <exception cref="ArgumentNullException"><paramref name="hand"/> 或 <paramref name="melds"/> 为 null。</exception>
    public IReadOnlyList<TileType> GetWaits(
        IReadOnlyList<Tile> hand,
        IReadOnlyList<Meld> melds,
        TileType joker,
        Func<ushort, bool>? isTileTypeInPool = null)
    {
        ArgumentNullException.ThrowIfNull(hand);
        ArgumentNullException.ThrowIfNull(melds);

        if (hand.Count + ((long)TilesPerMeld * melds.Count) != ReadyHandSize)
        {
            return Array.Empty<TileType>();
        }

        IReadOnlyList<TileType> regular = _wins.GetWinningTypes(hand, melds, joker);
        bool canSpecial = melds.Count == 0 && hand.Count == ReadyHandSize;
        IReadOnlyList<TileType> sevenPairs = canSpecial
            ? _wins.GetSevenPairsWinningTypes(hand, joker)
            : Array.Empty<TileType>();
        IReadOnlyList<TileType> thirteenOrphans = canSpecial
            ? _wins.GetThirteenOrphansWinningTypes(hand, joker)
            : Array.Empty<TileType>();
        if (sevenPairs.Count == 0 && thirteenOrphans.Count == 0)
        {
            if (regular.Count == 0)
            {
                return Array.Empty<TileType>();
            }

            if (isTileTypeInPool is null)
            {
                return regular.ToArray();
            }

            return regular.Where(type => isTileTypeInPool(type.Id)).ToArray();
        }

        var byId = new SortedDictionary<ushort, TileType>();
        foreach (TileType type in regular)
        {
            if (isTileTypeInPool is null || isTileTypeInPool(type.Id))
            {
                byId[type.Id] = type;
            }
        }

        foreach (TileType type in sevenPairs)
        {
            if (isTileTypeInPool is null || isTileTypeInPool(type.Id))
            {
                byId[type.Id] = type;
            }
        }

        foreach (TileType type in thirteenOrphans)
        {
            if (isTileTypeInPool is null || isTileTypeInPool(type.Id))
            {
                byId[type.Id] = type;
            }
        }

        return byId.Values.ToArray();
    }

    /// <summary>
    /// 14 张折算手牌：打出每个牌种后的听牌集合；仅含听牌非空的牌种，键为被打出牌种 Id。
    /// 鬼牌牌种不作为打出候选；折算张数不是 14 时返回空字典。
    /// </summary>
    /// <param name="hand">手牌；只读。</param>
    /// <param name="melds">副露；只读。</param>
    /// <param name="joker">鬼牌牌种；无鬼牌传 <c>default(TileType)</c>。</param>
    /// <param name="isTileTypeInPool">可选牌池过滤谓词；非空时剔除不在当前牌池内的牌种。</param>
    /// <exception cref="ArgumentNullException"><paramref name="hand"/> 或 <paramref name="melds"/> 为 null。</exception>
    public IReadOnlyDictionary<ushort, IReadOnlyList<TileType>> GetDiscardWaits(
        IReadOnlyList<Tile> hand,
        IReadOnlyList<Meld> melds,
        TileType joker,
        Func<ushort, bool>? isTileTypeInPool = null)
    {
        ArgumentNullException.ThrowIfNull(hand);
        ArgumentNullException.ThrowIfNull(melds);

        var result = new Dictionary<ushort, IReadOnlyList<TileType>>();
        if (hand.Count + ((long)TilesPerMeld * melds.Count) != DiscardHandSize)
        {
            return result;
        }

        bool jokerActive = joker.Id < TileTypeCount
            && (byte)joker.Suit is >= (byte)SuitType.Character and <= (byte)SuitType.Dragon;
        var seen = new HashSet<ushort>();
        var rest = new List<Tile>(hand.Count - 1);
        for (int index = 0; index < hand.Count; index++)
        {
            ushort typeId = hand[index].Type.Id;
            if ((jokerActive && typeId == joker.Id) || !seen.Add(typeId))
            {
                continue;
            }

            rest.Clear();
            for (int other = 0; other < hand.Count; other++)
            {
                if (other != index)
                {
                    rest.Add(hand[other]);
                }
            }

            IReadOnlyList<TileType> waits = GetWaits(rest, melds, joker, isTileTypeInPool);
            if (waits.Count > 0)
            {
                result[typeId] = waits;
            }
        }

        return result;
    }

    /// <summary>
    /// 判断 13 张折算手牌的听牌集合是否覆盖全部物理可摸牌种（在 <paramref name="hand"/> 与 <paramref name="melds"/> 中不足 4 张的牌种）。
    /// 持杠或同牌种已占满 4 张时可摸牌种数小于 34，仍视为「任意牌」。
    /// </summary>
    /// <param name="hand">13 张折算手牌；只读。</param>
    /// <param name="melds">己方副露；只读。</param>
    /// <param name="waits">该手牌对应的听牌集合。</param>
    /// <exception cref="ArgumentNullException">任一参数为 null。</exception>
    public static bool IsAnyTileWait(
        IReadOnlyList<Tile> hand,
        IReadOnlyList<Meld> melds,
        IReadOnlyList<TileType> waits,
        Func<ushort, bool>? isTileTypeInPool = null)
    {
        ArgumentNullException.ThrowIfNull(hand);
        ArgumentNullException.ThrowIfNull(melds);
        ArgumentNullException.ThrowIfNull(waits);

        return IsAnyTileWaitInternal(hand, melds, hasDiscard: false, discardTypeId: 0, waits, isTileTypeInPool);
    }

    /// <summary>
    /// 判断 14 张折算手牌打出 <paramref name="discardTypeId"/> 后，听牌集合是否覆盖全部物理可摸牌种。
    /// </summary>
    /// <param name="hand">14 张折算手牌；只读。</param>
    /// <param name="melds">己方副露；只读。</param>
    /// <param name="discardTypeId">模拟打出的牌种 Id。</param>
    /// <param name="waits">打出该牌种后的听牌集合。</param>
    /// <param name="isTileTypeInPool">可选牌池过滤谓词。</param>
    /// <exception cref="ArgumentNullException">任一参数为 null。</exception>
    public static bool IsAnyTileWaitAfterDiscard(
        IReadOnlyList<Tile> hand,
        IReadOnlyList<Meld> melds,
        ushort discardTypeId,
        IReadOnlyList<TileType> waits,
        Func<ushort, bool>? isTileTypeInPool = null)
    {
        ArgumentNullException.ThrowIfNull(hand);
        ArgumentNullException.ThrowIfNull(melds);
        ArgumentNullException.ThrowIfNull(waits);

        return IsAnyTileWaitInternal(hand, melds, hasDiscard: true, discardTypeId, waits, isTileTypeInPool);
    }

    private static bool IsAnyTileWaitInternal(
        IReadOnlyList<Tile> hand,
        IReadOnlyList<Meld> melds,
        bool hasDiscard,
        ushort discardTypeId,
        IReadOnlyList<TileType> waits,
        Func<ushort, bool>? isTileTypeInPool)
    {
        Span<byte> counts = stackalloc byte[TileTypeCount];
        for (int index = 0; index < hand.Count; index++)
        {
            ushort id = hand[index].Type.Id;
            if (!hand[index].IsUnknown && id < TileTypeCount)
            {
                counts[id]++;
            }
        }

        for (int meldIndex = 0; meldIndex < melds.Count; meldIndex++)
        {
            IReadOnlyList<Tile> tiles = melds[meldIndex].Tiles;
            for (int tileIndex = 0; tileIndex < tiles.Count; tileIndex++)
            {
                ushort id = tiles[tileIndex].Type.Id;
                if (!tiles[tileIndex].IsUnknown && id < TileTypeCount)
                {
                    counts[id]++;
                }
            }
        }

        if (hasDiscard && discardTypeId < TileTypeCount && counts[discardTypeId] > 0)
        {
            counts[discardTypeId]--;
        }

        int drawableTypes = 0;
        for (int typeId = 0; typeId < TileTypeCount; typeId++)
        {
            if (isTileTypeInPool is not null && !isTileTypeInPool((ushort)typeId))
            {
                continue;
            }

            if (counts[typeId] < 4)
            {
                drawableTypes++;
            }
        }

        return drawableTypes > 0 && waits.Count >= drawableTypes;
    }
}