using System.Globalization;
using Mahjong.Core.Bot;
using Mahjong.Core.Content;
using Mahjong.Core.Protocol;
using Mahjong.Core.Rules;
using Mahjong.Session.Replay;

namespace Mahjong.Session;

/// <summary>
/// <see cref="MatchRules"/> 在握手 <c>Welcome.Settings</c> 与回放 <c>ReplayHeader.Settings</c> 之间的共享编解码。
/// 缺失字段自动回退到 <see cref="MatchRules.FromContent"/>，保证旧回放与默认六键握手向后兼容。
/// </summary>
public static class MatchRulesCodec
{
    /// <summary>鬼牌模式键（0=无鬼，1=固定牌种，2=翻鬼）。</summary>
    public const string JokerModeKey = "jokerMode";

    /// <summary>固定鬼牌牌种 id 键（0–33；非固定模式写 0）。</summary>
    public const string JokerTypeIdKey = "jokerTypeId";

    /// <summary>牌池模式键（0=常规136，1=无风箭108/112）。</summary>
    public const string TilePoolKey = "tilePool";

    /// <summary>总局数键（1–16）。</summary>
    public const string TotalRoundsKey = "totalRounds";

    /// <summary>翻马张数键（0–16）。</summary>
    public const string HorseCountKey = "horseCount";

    /// <summary>Bot 难度键（0=简单，1=普通，2=困难）。</summary>
    public const string BotDifficultyKey = "botDifficulty";

    /// <summary>将玩法规则编码为 6 条握手 settings 项。</summary>
    public static WelcomeSetting[] ToWelcomeSettings(MatchRules rules)
    {
        ArgumentNullException.ThrowIfNull(rules);
        rules.Validate();
        ushort jokerTypeId = rules.Joker.Mode == JokerMode.FixedType && rules.Joker.Type is { } jt ? jt.Id : (ushort)0;
        return
        [
            new(JokerModeKey, ((byte)rules.Joker.Mode).ToString(CultureInfo.InvariantCulture)),
            new(JokerTypeIdKey, jokerTypeId.ToString(CultureInfo.InvariantCulture)),
            new(TilePoolKey, ((byte)rules.TilePool).ToString(CultureInfo.InvariantCulture)),
            new(TotalRoundsKey, rules.TotalRounds.ToString(CultureInfo.InvariantCulture)),
            new(HorseCountKey, rules.HorseCount.ToString(CultureInfo.InvariantCulture)),
            new(BotDifficultyKey, ((byte)rules.BotDifficulty).ToString(CultureInfo.InvariantCulture)),
        ];
    }

    /// <summary>将玩法规则编码为 6 条回放 header settings 项。</summary>
    public static ReplaySettingsEntry[] ToReplaySettings(MatchRules rules)
    {
        ArgumentNullException.ThrowIfNull(rules);
        rules.Validate();
        ushort jokerTypeId = rules.Joker.Mode == JokerMode.FixedType && rules.Joker.Type is { } jt ? jt.Id : (ushort)0;
        return
        [
            new(JokerModeKey, ((byte)rules.Joker.Mode).ToString(CultureInfo.InvariantCulture)),
            new(JokerTypeIdKey, jokerTypeId.ToString(CultureInfo.InvariantCulture)),
            new(TilePoolKey, ((byte)rules.TilePool).ToString(CultureInfo.InvariantCulture)),
            new(TotalRoundsKey, rules.TotalRounds.ToString(CultureInfo.InvariantCulture)),
            new(HorseCountKey, rules.HorseCount.ToString(CultureInfo.InvariantCulture)),
            new(BotDifficultyKey, ((byte)rules.BotDifficulty).ToString(CultureInfo.InvariantCulture)),
        ];
    }

    /// <summary>从握手 settings 解析玩法规则；缺失键回退至 <paramref name="content"/> 缺省值。</summary>
    public static MatchRules ParseOrDefault(IReadOnlyList<WelcomeSetting>? settings, ContentCatalog content)
    {
        ArgumentNullException.ThrowIfNull(content);
        MatchRules fallback = MatchRules.FromContent(content);
        if (settings is null || settings.Count == 0)
        {
            return fallback;
        }

        return ParseCore(
            settings.Count,
            index => (settings[index].Key, settings[index].Value),
            fallback);
    }

    /// <summary>从回放 header settings 解析玩法规则；缺失键回退至 <paramref name="content"/> 缺省值。</summary>
    public static MatchRules ParseOrDefault(IReadOnlyList<ReplaySettingsEntry>? settings, ContentCatalog content)
    {
        ArgumentNullException.ThrowIfNull(content);
        MatchRules fallback = MatchRules.FromContent(content);
        if (settings is null || settings.Count == 0)
        {
            return fallback;
        }

        return ParseCore(
            settings.Count,
            index => (settings[index].Key, settings[index].Value),
            fallback);
    }

    private static MatchRules ParseCore(int count, Func<int, (string Key, string Value)> getEntry, MatchRules fallback)
    {
        JokerMode jokerMode = fallback.Joker.Mode;
        ushort jokerTypeId = fallback.Joker.Type?.Id ?? MatchRules.RedDragonTypeId;
        TilePoolMode tilePool = fallback.TilePool;
        byte totalRounds = fallback.TotalRounds;
        int horseCount = fallback.HorseCount;
        BotDifficulty botDifficulty = fallback.BotDifficulty;

        for (int index = 0; index < count; index++)
        {
            (string key, string value) = getEntry(index);
            switch (key)
            {
                case JokerModeKey when byte.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out byte parsedMode)
                    && parsedMode <= (byte)JokerMode.FlipIndicator:
                    jokerMode = (JokerMode)parsedMode;
                    break;
                case JokerTypeIdKey when ushort.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out ushort parsedTypeId)
                    && parsedTypeId < MatchRules.TotalTileTypeCount:
                    jokerTypeId = parsedTypeId;
                    break;
                case TilePoolKey when byte.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out byte parsedPool)
                    && parsedPool <= (byte)TilePoolMode.NoHonors108:
                    tilePool = (TilePoolMode)parsedPool;
                    break;
                case TotalRoundsKey when byte.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out byte parsedRounds)
                    && parsedRounds is >= MatchRules.MinRounds and <= MatchRules.MaxRounds:
                    totalRounds = parsedRounds;
                    break;
                case HorseCountKey when int.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out int parsedHorses)
                    && parsedHorses is >= MatchRules.MinHorseCount and <= MatchRules.MaxHorseCount:
                    horseCount = parsedHorses;
                    break;
                case BotDifficultyKey when byte.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out byte parsedDiff)
                    && parsedDiff <= (byte)BotDifficulty.Hard:
                    botDifficulty = (BotDifficulty)parsedDiff;
                    break;
            }
        }

        JokerRule joker = jokerMode switch
        {
            JokerMode.FixedType => new JokerRule(JokerMode.FixedType, MatchRules.TileTypeFromId(jokerTypeId)),
            JokerMode.FlipIndicator => new JokerRule(JokerMode.FlipIndicator, null),
            _ => new JokerRule(JokerMode.None, null),
        };

        return new MatchRules(joker, tilePool, totalRounds, horseCount, botDifficulty);
    }
}
