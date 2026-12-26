using Mahjong.Core.Bot;
using Mahjong.Core.Content;

namespace Mahjong.Core.Rules;

/// <summary>牌池模式。数值参与会话配置、握手 settings 与回放 header 编码。</summary>
public enum TilePoolMode : byte
{
    /// <summary>常规 136 张（万/筒/条/风/箭，34 种 × 4）。</summary>
    Standard136 = 0,

    /// <summary>无风箭 108 张（万/筒/条，27 种 × 4）；固定红中鬼或固定白板鬼时自动加回对应 4 张（实际 112 张）。</summary>
    NoHonors108 = 1,
}

/// <summary>
/// 一场对局的玩法规则组合（D29）：鬼牌模式、牌池、总局数与翻马张数。
/// 不可变值记录，AOT 安全，无时钟/随机/IO 依赖。
/// </summary>
/// <param name="Joker">鬼牌规则（无鬼 / 固定红中或白板 / 翻鬼）。</param>
/// <param name="TilePool">牌池模式（常规 136 张或无风箭 108/112 张）。</param>
/// <param name="TotalRounds">总局数（1–16，界面预设 4/8/16）。</param>
/// <param name="HorseCount">胡牌翻马张数（0–16，界面预设 0/2/4/6/8）。</param>
/// <param name="BotDifficulty">Bot 策略难度（默认 <see cref="BotDifficulty.Normal"/>）。</param>
public sealed record MatchRules(
    JokerRule Joker,
    TilePoolMode TilePool = TilePoolMode.Standard136,
    byte TotalRounds = MatchRules.DefaultTotalRounds,
    int HorseCount = MatchRules.DefaultHorseCount,
    BotDifficulty BotDifficulty = BotDifficulty.Normal)
{
    /// <summary>红中牌种 id（Dragon 1）。</summary>
    public const ushort RedDragonTypeId = 31;

    /// <summary>白板牌种 id（Dragon 3）。</summary>
    public const ushort WhiteDragonTypeId = 33;

    /// <summary>总牌种数（万/筒/条 27 + 风 4 + 箭 3）。</summary>
    public const int TotalTileTypeCount = 34;

    /// <summary>序数牌（万/筒/条）牌种数。</summary>
    public const int NumberTileTypeCount = 27;

    /// <summary>单牌种物理牌张数。</summary>
    public const int CopiesPerType = 4;

    /// <summary>缺省总局数。</summary>
    public const byte DefaultTotalRounds = 8;

    /// <summary>总局数下界（含）。</summary>
    public const byte MinRounds = 1;

    /// <summary>总局数上界（含）。</summary>
    public const byte MaxRounds = 16;

    /// <summary>缺省翻马张数。</summary>
    public const int DefaultHorseCount = 4;

    /// <summary>翻马张数下界（含）。</summary>
    public const int MinHorseCount = 0;

    /// <summary>翻马张数上界（含）。</summary>
    public const int MaxHorseCount = 16;

    /// <summary>红中牌种。</summary>
    public static TileType RedDragonType => new(RedDragonTypeId, SuitType.Dragon, 1);

    /// <summary>白板牌种。</summary>
    public static TileType WhiteDragonType => new(WhiteDragonTypeId, SuitType.Dragon, 3);

    /// <summary>默认玩法：固定红中鬼 · 136 张 · 8 局 · 4 马。</summary>
    public static MatchRules Default { get; } = new(
        new JokerRule(JokerMode.FixedType, RedDragonType),
        TilePoolMode.Standard136,
        DefaultTotalRounds,
        DefaultHorseCount);

    /// <summary>从只读内容目录派生默认玩法（兼容既有调用方）。</summary>
    public static MatchRules FromContent(ContentCatalog content)
    {
        ArgumentNullException.ThrowIfNull(content);
        int horseCount = Math.Clamp(content.Variants.HorseCount, MinHorseCount, MaxHorseCount);
        return new MatchRules(
            content.Joker,
            TilePoolMode.Standard136,
            DefaultTotalRounds,
            horseCount);
    }

    /// <summary>校验规则字段合法性；非法抛 <see cref="ArgumentOutOfRangeException"/> 或 <see cref="ArgumentException"/>。</summary>
    public void Validate()
    {
        if (TotalRounds is < MinRounds or > MaxRounds)
        {
            throw new ArgumentOutOfRangeException(
                nameof(TotalRounds),
                TotalRounds,
                $"总局数必须在 {MinRounds}–{MaxRounds} 之间。");
        }

        if (HorseCount is < MinHorseCount or > MaxHorseCount)
        {
            throw new ArgumentOutOfRangeException(
                nameof(HorseCount),
                HorseCount,
                $"翻马张数必须在 {MinHorseCount}–{MaxHorseCount} 之间。");
        }

        if (TilePool is not (TilePoolMode.Standard136 or TilePoolMode.NoHonors108))
        {
            throw new ArgumentOutOfRangeException(nameof(TilePool), TilePool, "不支持的牌池模式。");
        }

        if (BotDifficulty is not (BotDifficulty.Easy or BotDifficulty.Normal or BotDifficulty.Hard))
        {
            throw new ArgumentOutOfRangeException(nameof(BotDifficulty), BotDifficulty, "不支持的 Bot 难度。");
        }

        switch (Joker.Mode)
        {
            case JokerMode.None:
            case JokerMode.FlipIndicator:
                break;
            case JokerMode.FixedType:
                if (Joker.Type is not TileType jokerType || jokerType.Id >= TotalTileTypeCount
                    || (byte)jokerType.Suit is < (byte)SuitType.Character or > (byte)SuitType.Dragon)
                {
                    throw new ArgumentException("固定鬼牌模式必须指定合法牌种（id 0–33）。", nameof(Joker));
                }

                break;
            default:
                throw new ArgumentOutOfRangeException(nameof(Joker), Joker.Mode, "不支持的鬼牌模式。");
        }
    }

    /// <summary>判断指定牌种 id（0–33）是否包含在当前牌池中。</summary>
    public bool IsTileTypeInPool(ushort typeId)
    {
        if (typeId >= TotalTileTypeCount)
        {
            return false;
        }

        if (TilePool == TilePoolMode.Standard136)
        {
            return true;
        }

        if (typeId < NumberTileTypeCount)
        {
            return true;
        }

        return Joker.Mode == JokerMode.FixedType
            && Joker.Type is TileType jokerType
            && jokerType.Id == typeId;
    }

    /// <summary>当前牌池物理牌总数（136 / 108 / 112）。</summary>
    public int DeckTileCount
    {
        get
        {
            int count = 0;
            for (ushort typeId = 0; typeId < TotalTileTypeCount; typeId++)
            {
                if (IsTileTypeInPool(typeId))
                {
                    count += CopiesPerType;
                }
            }

            return count;
        }
    }

    /// <summary>按牌种升序生成当前牌池全部物理牌 id（<c>typeId * 4 + copy + 1</c>）。</summary>
    public ushort[] BuildPhysicalTileIds()
    {
        ushort[] ids = new ushort[DeckTileCount];
        int cursor = 0;
        for (ushort typeId = 0; typeId < TotalTileTypeCount; typeId++)
        {
            if (!IsTileTypeInPool(typeId))
            {
                continue;
            }

            for (int copy = 0; copy < CopiesPerType; copy++)
            {
                ids[cursor++] = (ushort)((typeId * CopiesPerType) + copy + 1);
            }
        }

        return ids;
    }

    /// <summary>由翻鬼指示牌推导同花色下一张单鬼（9→1、北→东、白→中）。</summary>
    public static TileType ResolveFlippedJoker(TileType indicator) => indicator.Suit switch
    {
        SuitType.Character => CreateTileType(SuitType.Character, (byte)(indicator.Rank == 9 ? 1 : indicator.Rank + 1)),
        SuitType.Dot => CreateTileType(SuitType.Dot, (byte)(indicator.Rank == 9 ? 1 : indicator.Rank + 1)),
        SuitType.Bamboo => CreateTileType(SuitType.Bamboo, (byte)(indicator.Rank == 9 ? 1 : indicator.Rank + 1)),
        SuitType.Wind => CreateTileType(SuitType.Wind, (byte)(indicator.Rank == 4 ? 1 : indicator.Rank + 1)),
        SuitType.Dragon => CreateTileType(SuitType.Dragon, (byte)(indicator.Rank == 3 ? 1 : indicator.Rank + 1)),
        _ => throw new ArgumentOutOfRangeException(nameof(indicator), indicator.Suit, "翻鬼指示牌花色非法。"),
    };

    /// <summary>按固定内容布局由牌种 id（0–33）构造 <see cref="TileType"/>。</summary>
    public static TileType TileTypeFromId(ushort typeId) => typeId switch
    {
        <= 8 => new TileType(typeId, SuitType.Character, (byte)(typeId + 1)),
        <= 17 => new TileType(typeId, SuitType.Dot, (byte)(typeId - 8)),
        <= 26 => new TileType(typeId, SuitType.Bamboo, (byte)(typeId - 17)),
        <= 30 => new TileType(typeId, SuitType.Wind, (byte)(typeId - 26)),
        <= 33 => new TileType(typeId, SuitType.Dragon, (byte)(typeId - 30)),
        _ => throw new ArgumentOutOfRangeException(nameof(typeId), typeId, "牌种 id 必须在 0–33。"),
    };

    /// <summary>输出人类可读的玩法摘要（如 <c>红中鬼 · 136张 · 8局 · 4马 · 普通AI</c>）。</summary>
    public string FormatSummary()
    {
        string jokerText = Joker.Mode switch
        {
            JokerMode.None => "无鬼",
            JokerMode.FlipIndicator => "翻鬼",
            JokerMode.FixedType when Joker.Type?.Id == RedDragonTypeId => "红中鬼",
            JokerMode.FixedType when Joker.Type?.Id == WhiteDragonTypeId => "白板鬼",
            JokerMode.FixedType when Joker.Type is { } custom => $"鬼#{custom.Id}",
            _ => "无鬼",
        };
        string botText = BotDifficulty switch
        {
            BotDifficulty.Easy => "简单AI",
            BotDifficulty.Hard => "困难AI",
            _ => "普通AI",
        };
        return $"{jokerText} · {DeckTileCount}张 · {TotalRounds}局 · {HorseCount}马 · {botText}";
    }

    private static TileType CreateTileType(SuitType suit, byte rank) => suit switch
    {
        SuitType.Character => new TileType((ushort)(rank - 1), suit, rank),
        SuitType.Dot => new TileType((ushort)(8 + rank), suit, rank),
        SuitType.Bamboo => new TileType((ushort)(17 + rank), suit, rank),
        SuitType.Wind => new TileType((ushort)(26 + rank), suit, rank),
        SuitType.Dragon => new TileType((ushort)(30 + rank), suit, rank),
        _ => throw new ArgumentOutOfRangeException(nameof(suit), suit, "花色非法。"),
    };
}
