using Mahjong.Core.Crypto;
using Mahjong.Core.Protocol;

namespace Mahjong.Session.Settings;

/// <summary>按头像性别划分的预设 Bot 昵称词库；纯静态只读表，AOT 安全。</summary>
public static class BotNamePool
{
    /// <summary>男头像 Bot 候选昵称（20 项，均不超过 <see cref="ClientSettingsData.MaxPlayerNameLength"/>）。</summary>
    public static IReadOnlyList<string> MaleNames { get; } =
    [
        "阿强",
        "辉哥",
        "老陈",
        "阿杰",
        "大伟",
        "明仔",
        "阿豪",
        "国叔",
        "森哥",
        "文仔",
        "靓仔东",
        "肥仔聪",
        "发财仔",
        "叉烧包",
        "猪脚饭",
        "摸鱼王",
        "老江湖",
        "杠上花",
        "干炒牛河",
        "大侠风",
    ];

    /// <summary>女头像 Bot 候选昵称（20 项，均不超过 <see cref="ClientSettingsData.MaxPlayerNameLength"/>）。</summary>
    public static IReadOnlyList<string> FemaleNames { get; } =
    [
        "阿芳",
        "晓敏",
        "琪琪",
        "阿珍",
        "嘉嘉",
        "雯雯",
        "小琳",
        "慧姐",
        "阿玲",
        "思思",
        "双皮奶",
        "杨枝甘露",
        "小奶糖",
        "蜜桃酱",
        "甜心兔",
        "阿梨",
        "冻鸳鸯",
        "糯米糍",
        "红豆冰",
        "小锦鲤",
    ];

    /// <summary>按语音性别线取值（<see cref="VoiceGenders"/>）返回对应昵称池。</summary>
    public static IReadOnlyList<string> ForVoiceGender(byte voiceGender) =>
        voiceGender == VoiceGenders.Male ? MaleNames : FemaleNames;

    /// <summary>按内置头像编号（1–18）返回对应性别昵称池。</summary>
    public static IReadOnlyList<string> ForAvatar(ushort avatarId) =>
        ForVoiceGender(VoiceGenders.ForAvatar(avatarId));

    /// <summary>
    /// 按语音性别从对应池随机抽取一个昵称；传入 <paramref name="exclude"/> 时避开已占用的名字，
    /// 若整池均被排除则回退到全池随机。
    /// </summary>
    /// <param name="voiceGender">语音性别线取值（<see cref="VoiceGenders.Male"/> / <see cref="VoiceGenders.Female"/>）。</param>
    /// <param name="exclude">希望避开的名字集合；可为 null。</param>
    /// <param name="rng">随机数源；null 时使用操作系统熵源 <see cref="EntropySource.GetInt32(int)"/>。</param>
    public static string PickRandom(byte voiceGender, IReadOnlySet<string>? exclude = null, Random? rng = null)
    {
        IReadOnlyList<string> pool = ForVoiceGender(voiceGender);
        if (exclude is null || exclude.Count == 0)
        {
            return pool[NextIndex(pool.Count, rng)];
        }

        int available = 0;
        for (int i = 0; i < pool.Count; i++)
        {
            if (!exclude.Contains(pool[i]))
            {
                available++;
            }
        }

        if (available == 0)
        {
            return pool[NextIndex(pool.Count, rng)];
        }

        int pick = NextIndex(available, rng);
        for (int i = 0; i < pool.Count; i++)
        {
            if (exclude.Contains(pool[i]))
            {
                continue;
            }

            if (pick == 0)
            {
                return pool[i];
            }

            pick--;
        }

        return pool[0];
    }

    /// <summary>按内置头像编号（1–18）从对应性别池随机抽取一个昵称。</summary>
    public static string PickForAvatar(ushort avatarId, IReadOnlySet<string>? exclude = null, Random? rng = null) =>
        PickRandom(VoiceGenders.ForAvatar(avatarId), exclude, rng);

    private static int NextIndex(int count, Random? rng) =>
        rng is not null ? rng.Next(count) : EntropySource.GetInt32(count);
}
