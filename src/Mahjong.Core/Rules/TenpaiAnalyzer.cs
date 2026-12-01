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
    /// 13 张折算手牌的听牌集合：常规胡与七对的并集，按 <see cref="TileType.Id"/> 升序、不重复。
    /// 七对仅在无副露且手牌恰 13 张时计算；折算张数不是 13 时返回空。
    /// </summary>
    /// <param name="hand">手牌；只读。</param>
    /// <param name="melds">副露；只读。</param>
    /// <param name="joker">鬼牌牌种；无鬼牌传 <c>default(TileType)</c>。</param>
    /// <exception cref="ArgumentNullException"><paramref name="hand"/> 或 <paramref name="melds"/> 为 null。</exception>
    public IReadOnlyList<TileType> GetWaits(IReadOnlyList<Tile> hand, IReadOnlyList<Meld> melds, TileType joker)
    {
        ArgumentNullException.ThrowIfNull(hand);
        ArgumentNullException.ThrowIfNull(melds);

        if (hand.Count + ((long)TilesPerMeld * melds.Count) != ReadyHandSize)
        {
            return Array.Empty<TileType>();
        }

        IReadOnlyList<TileType> regular = _wins.GetWinningTypes(hand, melds, joker);
        IReadOnlyList<TileType> sevenPairs = melds.Count == 0 && hand.Count == ReadyHandSize
            ? _wins.GetSevenPairsWinningTypes(hand, joker)
            : Array.Empty<TileType>();
        if (sevenPairs.Count == 0)
        {
            return regular.Count == 0 ? Array.Empty<TileType>() : regular.ToArray();
        }

        var byId = new SortedDictionary<ushort, TileType>();
        foreach (TileType type in regular)
        {
            byId[type.Id] = type;
        }

        foreach (TileType type in sevenPairs)
        {
            byId[type.Id] = type;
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
    /// <exception cref="ArgumentNullException"><paramref name="hand"/> 或 <paramref name="melds"/> 为 null。</exception>
    public IReadOnlyDictionary<ushort, IReadOnlyList<TileType>> GetDiscardWaits(
        IReadOnlyList<Tile> hand,
        IReadOnlyList<Meld> melds,
        TileType joker)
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

            IReadOnlyList<TileType> waits = GetWaits(rest, melds, joker);
            if (waits.Count > 0)
            {
                result[typeId] = waits;
            }
        }

        return result;
    }
}