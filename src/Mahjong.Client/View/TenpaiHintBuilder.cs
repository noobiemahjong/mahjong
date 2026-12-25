using Mahjong.Core.Rules;

namespace Mahjong.Client.View;

/// <summary>
/// 听牌提示构建器：把己方手牌/副露与各牌种可见张数折成 <see cref="TenpaiHint"/>。
/// 听牌集合按「己方手牌物理牌 id 集 + 副露数 + 鬼牌牌种 + 阶段」缓存，命中时只重算剩余张数，
/// 每帧调用不会重复运行 <see cref="TenpaiAnalyzer.GetDiscardWaits"/>。仅限主线程使用。
/// </summary>
public sealed class TenpaiHintBuilder
{
    private readonly TenpaiAnalyzer _analyzer;

    private ushort[]? _cachedHand;
    private int _cachedMeldCount = -1;
    private ushort _cachedJoker;
    private bool _cachedJokerActive;
    private TilePoolMode _cachedPoolMode;
    private TenpaiPhase _cachedPhase;
    private IReadOnlyDictionary<ushort, IReadOnlyList<TileType>>? _cachedDiscard;
    private IReadOnlyList<TileType>? _cachedWaits;

    /// <summary>创建构建器。</summary>
    /// <param name="wins">胡牌判定器。</param>
    /// <exception cref="ArgumentNullException"><paramref name="wins"/> 为 null。</exception>
    public TenpaiHintBuilder(IWinChecker wins)
    {
        ArgumentNullException.ThrowIfNull(wins);
        _analyzer = new TenpaiAnalyzer(wins);
    }

    /// <summary>已重算听牌集合的次数；缓存命中不增加，供测试与诊断。</summary>
    public int AnalyzeCount { get; private set; }

    /// <summary>
    /// 构建提示。<paramref name="inRound"/> 为 false（局间/终局/观战/回放）或折算张数不是 13/14 时返回 null；
    /// 折算 14 张且 <paramref name="selfDiscardTurn"/> 为 <see cref="TenpaiPhase.Discarding"/>，
    /// 折算 13 张且不是出牌回合为 <see cref="TenpaiPhase.Waiting"/>，其余返回 null；无听牌同样返回 null。
    /// </summary>
    /// <param name="selfHand">己方手牌。</param>
    /// <param name="selfMelds">己方副露。</param>
    /// <param name="visibleByType">长度 34 的可见张数（己方手牌 + 四家全部副露 + 四家弃牌）。</param>
    /// <param name="joker">鬼牌牌种；无鬼牌传 <c>default</c>。</param>
    /// <param name="selfDiscardTurn">己方开放请求是否允许出牌。</param>
    /// <param name="inRound">是否处于局中且为己方视角。</param>
    /// <param name="poolMode">当前牌池模式（用于过滤听牌与剩余张数）。</param>
    /// <param name="isTileTypeInPool">可选牌池谓词（无风箭时需保留固定鬼牌）。</param>
    public TenpaiHint? Build(
        IReadOnlyList<Tile> selfHand,
        IReadOnlyList<Meld> selfMelds,
        int[] visibleByType,
        TileType joker,
        bool selfDiscardTurn,
        bool inRound,
        TilePoolMode poolMode = TilePoolMode.Standard136,
        Func<ushort, bool>? isTileTypeInPool = null)
    {
        ArgumentNullException.ThrowIfNull(selfHand);
        ArgumentNullException.ThrowIfNull(selfMelds);
        ArgumentNullException.ThrowIfNull(visibleByType);

        if (!inRound)
        {
            return null;
        }

        int folded = selfHand.Count + (3 * selfMelds.Count);
        TenpaiPhase phase;
        if (folded == 14 && selfDiscardTurn)
        {
            phase = TenpaiPhase.Discarding;
        }
        else if (folded == 13 && !selfDiscardTurn)
        {
            phase = TenpaiPhase.Waiting;
        }
        else
        {
            return null;
        }

        Analyze(selfHand, selfMelds, joker, phase, poolMode, isTileTypeInPool);
        int[] remaining = VisibleTileCounter.Remaining(visibleByType, isTileTypeInPool);
        bool jokerActive = IsJokerActive(joker);

        if (phase == TenpaiPhase.Waiting)
        {
            IReadOnlyList<TenpaiWait> waits = ToWaits(_cachedWaits!, remaining, joker, jokerActive);
            bool isAny = TenpaiAnalyzer.IsAnyTileWait(selfHand, selfMelds, _cachedWaits!, isTileTypeInPool);
            return waits.Count == 0
                ? null
                : new TenpaiHint(phase, EmptyHints, waits, Sign(phase, null, waits, isAny, null), IsAnyWait: isAny);
        }

        if (_cachedDiscard!.Count == 0)
        {
            return null;
        }

        var hints = new Dictionary<ushort, IReadOnlyList<TenpaiWait>>(_cachedDiscard.Count);
        HashSet<ushort>? anyDiscardTypes = null;
        foreach (KeyValuePair<ushort, IReadOnlyList<TileType>> pair in _cachedDiscard)
        {
            hints[pair.Key] = ToWaits(pair.Value, remaining, joker, jokerActive);
            if (TenpaiAnalyzer.IsAnyTileWaitAfterDiscard(selfHand, selfMelds, pair.Key, pair.Value, isTileTypeInPool))
            {
                anyDiscardTypes ??= [];
                anyDiscardTypes.Add(pair.Key);
            }
        }

        return new TenpaiHint(
            phase,
            hints,
            [],
            Sign(phase, hints, [], isAnyWait: false, anyDiscardTypes),
            IsAnyWait: false,
            AnyDiscardTypes: anyDiscardTypes);
    }

    private static readonly IReadOnlyDictionary<ushort, IReadOnlyList<TenpaiWait>> EmptyHints =
        new Dictionary<ushort, IReadOnlyList<TenpaiWait>>();

    private static bool IsJokerActive(TileType joker) =>
        joker.Id < 34 && (byte)joker.Suit is >= (byte)SuitType.Character and <= (byte)SuitType.Dragon;

    private static List<TenpaiWait> ToWaits(
        IReadOnlyList<TileType> types,
        int[] remaining,
        TileType joker,
        bool jokerActive)
    {
        var waits = new List<TenpaiWait>(types.Count);
        foreach (TileType type in types)
        {
            int left = type.Id < remaining.Length ? remaining[type.Id] : 0;
            waits.Add(new TenpaiWait(type, left, jokerActive && type.Id == joker.Id));
        }

        return waits;
    }

    private static int Sign(
        TenpaiPhase phase,
        IReadOnlyDictionary<ushort, IReadOnlyList<TenpaiWait>>? hints,
        IReadOnlyList<TenpaiWait> waits,
        bool isAnyWait,
        IReadOnlySet<ushort>? anyDiscardTypes)
    {
        unchecked
        {
            int hash = (int)2166136261 ^ (int)phase ^ (isAnyWait ? 1 : 0) ^ ((anyDiscardTypes?.Count ?? 0) * 397);
            if (hints is not null)
            {
                foreach (ushort key in hints.Keys.Order())
                {
                    hash = (hash * 16777619) ^ key;
                    hash = Fold(hash, hints[key]);
                }
            }

            return Fold(hash, waits);
        }
    }

    private static int Fold(int hash, IReadOnlyList<TenpaiWait> waits)
    {
        unchecked
        {
            foreach (TenpaiWait wait in waits)
            {
                hash = (hash * 16777619) ^ wait.Type.Id;
                hash = (hash * 16777619) ^ wait.Remaining;
            }

            return hash;
        }
    }

    private void Analyze(
        IReadOnlyList<Tile> hand,
        IReadOnlyList<Meld> melds,
        TileType joker,
        TenpaiPhase phase,
        TilePoolMode poolMode,
        Func<ushort, bool>? isTileTypeInPool)
    {
        ushort[] ids = new ushort[hand.Count];
        for (int index = 0; index < ids.Length; index++)
        {
            ids[index] = hand[index].Id;
        }

        Array.Sort(ids);
        bool jokerActive = IsJokerActive(joker);
        if (_cachedHand is not null
            && _cachedMeldCount == melds.Count
            && _cachedJoker == joker.Id
            && _cachedJokerActive == jokerActive
            && _cachedPoolMode == poolMode
            && _cachedPhase == phase
            && _cachedHand.AsSpan().SequenceEqual(ids))
        {
            return;
        }

        AnalyzeCount++;
        _cachedHand = ids;
        _cachedMeldCount = melds.Count;
        _cachedJoker = joker.Id;
        _cachedJokerActive = jokerActive;
        _cachedPoolMode = poolMode;
        _cachedPhase = phase;
        if (phase == TenpaiPhase.Discarding)
        {
            _cachedDiscard = _analyzer.GetDiscardWaits(hand, melds, joker, isTileTypeInPool);
            _cachedWaits = null;
        }
        else
        {
            _cachedWaits = _analyzer.GetWaits(hand, melds, joker, isTileTypeInPool);
            _cachedDiscard = null;
        }
    }
}