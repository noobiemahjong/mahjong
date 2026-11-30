using System.Security.Cryptography;

namespace Mahjong.Session.Settings;

/// <summary>随机玩家昵称词库；纯静态只读表，AOT 安全。</summary>
public static class PlayerNamePool
{
    /// <summary>候选昵称列表（20 项，均不超过 <see cref="ClientSettingsData.MaxPlayerNameLength"/>）。</summary>
    public static IReadOnlyList<string> Names { get; } =
    [
        "螺蛳粉",
        "牛腩面",
        "天线得得B",
        "晴天",
        "咸鱼",
        "芋头",
        "蛋炒饭",
        "天才",
        "西瓜",
        "变相怪杰",
        "四驱兄弟",
        "西方白板",
        "麦兜",
        "蛋散",
        "菠萝包",
        "烧卖",
        "雪莉",
        "柯南",
        "苹果",
        "橙子",
    ];

    /// <summary>
    /// 随机抽取一个昵称；传入 <paramref name="exclude"/> 时尽量避开当前昵称，保证点击骰子总能换出新名字。
    /// </summary>
    /// <param name="exclude">希望避开的当前昵称；可为 null。</param>
    /// <param name="rng">随机数源；null 时使用加密随机源 <see cref="RandomNumberGenerator.GetInt32(int)"/>。</param>
    public static string PickRandom(string? exclude = null, Random? rng = null)
    {
        if (Names.Count <= 1 || string.IsNullOrEmpty(exclude))
        {
            return Names[NextIndex(Names.Count, rng)];
        }

        int excludedIndex = -1;
        for (int i = 0; i < Names.Count; i++)
        {
            if (string.Equals(Names[i], exclude, StringComparison.Ordinal))
            {
                excludedIndex = i;
                break;
            }
        }

        if (excludedIndex < 0)
        {
            return Names[NextIndex(Names.Count, rng)];
        }

        int pick = NextIndex(Names.Count - 1, rng);
        return Names[pick >= excludedIndex ? pick + 1 : pick];
    }

    private static int NextIndex(int count, Random? rng) =>
        rng is not null ? rng.Next(count) : RandomNumberGenerator.GetInt32(count);
}
