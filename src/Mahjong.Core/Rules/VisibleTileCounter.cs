namespace Mahjong.Core.Rules;

/// <summary>
/// 剩余张数计算：每牌种总数 4 张，减去己方可见张数，下限 0。
/// 可见张数 = 己方手牌 + 四家全部副露（含他家暗杠 4 张）+ 四家弃牌；汇总由调用方负责。
/// </summary>
public static class VisibleTileCounter
{
    /// <summary>牌种总数。</summary>
    public const int TileTypeCount = 34;

    /// <summary>单牌种的物理牌总数。</summary>
    public const int CopiesPerType = 4;

    /// <summary>按牌种 id 把一张牌计入可见张数；越界 id 忽略。</summary>
    /// <param name="visibleByType">长度至少 34 的计数数组。</param>
    /// <param name="typeId">牌种 id。</param>
    public static void Add(int[] visibleByType, ushort typeId)
    {
        ArgumentNullException.ThrowIfNull(visibleByType);
        if (typeId < TileTypeCount && typeId < visibleByType.Length)
        {
            visibleByType[typeId]++;
        }
    }

    /// <summary>每牌种剩余张数。</summary>
    /// <param name="visibleByType">各牌种可见张数，长度 34；不足的部分按 0 计。</param>
    /// <param name="isTileTypeInPool">可选牌池过滤谓词；不在当前牌池内的牌种剩余张数固定为 0。</param>
    /// <returns>长度 34 的剩余数组，每项在 0–4。</returns>
    /// <exception cref="ArgumentNullException"><paramref name="visibleByType"/> 为 null。</exception>
    public static int[] Remaining(IReadOnlyList<int> visibleByType, Func<ushort, bool>? isTileTypeInPool = null)
    {
        ArgumentNullException.ThrowIfNull(visibleByType);
        var remaining = new int[TileTypeCount];
        for (int typeId = 0; typeId < TileTypeCount; typeId++)
        {
            if (isTileTypeInPool is not null && !isTileTypeInPool((ushort)typeId))
            {
                remaining[typeId] = 0;
                continue;
            }

            int visible = typeId < visibleByType.Count ? visibleByType[typeId] : 0;
            remaining[typeId] = Math.Clamp(CopiesPerType - visible, 0, CopiesPerType);
        }

        return remaining;
    }
}