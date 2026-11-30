using Mahjong.Core.Rules;

namespace Mahjong.Core.Content;

/// <summary>牌面贴图的姿态；决定取立牌/倒牌/牌背哪一张图。</summary>
public enum TileSpritePose : byte
{
    /// <summary>立牌正面。</summary>
    Standing = 0,

    /// <summary>倒牌正面（牌河、副露、胡牌亮牌）。</summary>
    Flat = 1,

    /// <summary>立牌背面。</summary>
    BackStanding = 2,

    /// <summary>倒牌背面。</summary>
    BackFlat = 3,
}

/// <summary>
/// 客户端美术路径映射：逻辑牌种 + 相对座位 + 姿态 → 相对 <c>content/</c> 的资源路径。
/// 纯字符串计算，不触碰磁盘、不引用 Godot；Godot 侧按 <c>res://content/</c> 前缀加载。
/// </summary>
public static class TileArtPaths
{
    /// <summary>相对座位个数（0 己方下、1 右、2 上、3 左）。</summary>
    public const int RelativeSeatCount = 4;

    /// <summary>头像编号下界（含）。</summary>
    public const ushort MinAvatarId = 1;

    /// <summary>头像编号上界（含）。</summary>
    public const ushort MaxAvatarId = 18;

    /// <summary>牌面贴图文件名里的牌背编码。</summary>
    private const string BackCode = "00";

    /// <summary>
    /// 把牌种映射为贴图文件名里的两位编码：11–19 万、21–29 条、31–39 筒、41–44 风、51–53 箭。
    /// </summary>
    /// <param name="type">逻辑牌种；花色必须是五种已知花色之一。</param>
    /// <returns>两位十进制编码。</returns>
    /// <exception cref="ArgumentOutOfRangeException">花色未知或 rank 超出该花色上限。</exception>
    public static int ToLegacyCode(TileType type)
    {
        var (tens, maxRank) = type.Suit switch
        {
            SuitType.Character => (1, 9),
            SuitType.Bamboo => (2, 9),
            SuitType.Dot => (3, 9),
            SuitType.Wind => (4, 4),
            SuitType.Dragon => (5, 3),
            _ => throw new ArgumentOutOfRangeException(nameof(type), type.Suit, "unknown suit"),
        };

        if (type.Rank < 1 || type.Rank > maxRank)
        {
            throw new ArgumentOutOfRangeException(nameof(type), type.Rank, "rank out of range for suit");
        }

        return tens * 10 + type.Rank;
    }

    /// <summary>
    /// 牌面贴图路径，相对 <c>content/</c>，分隔符为 <c>/</c>。
    /// 己方（座位 0）立牌/倒牌有独立正面图；其余座位的正面一律用倒牌图，牌背区分立/倒。
    /// </summary>
    /// <param name="relativeSeat">相对座位 0–3。</param>
    /// <param name="pose">姿态。</param>
    /// <param name="type">逻辑牌种；牌背姿态下仍会校验其合法性。</param>
    /// <exception cref="ArgumentOutOfRangeException">座位、姿态或牌种非法。</exception>
    public static string RelativePath(byte relativeSeat, TileSpritePose pose, TileType type)
    {
        if (relativeSeat >= RelativeSeatCount)
        {
            throw new ArgumentOutOfRangeException(nameof(relativeSeat), relativeSeat, "relative seat must be 0..3");
        }

        var code = ToLegacyCode(type).ToString("D2", System.Globalization.CultureInfo.InvariantCulture);
        var file = (relativeSeat, pose) switch
        {
            (0, TileSpritePose.Standing) => $"0_{code}",
            (0, TileSpritePose.Flat) => $"1_{code}",
            (0, TileSpritePose.BackStanding or TileSpritePose.BackFlat) => $"1_{BackCode}",
            (_, TileSpritePose.BackStanding) => $"0_{BackCode}",
            (_, TileSpritePose.BackFlat) => $"1_{BackCode}",
            (_, TileSpritePose.Standing or TileSpritePose.Flat) => $"1_{code}",
            _ => throw new ArgumentOutOfRangeException(nameof(pose), pose, "unknown pose"),
        };

        return $"art/cards/{relativeSeat}/{file}.png";
    }

    /// <summary>标记贴图路径：joker / winning / discard / any / hand。</summary>
    /// <exception cref="ArgumentException">名字不在上述集合内。</exception>
    public static string MarkPath(string markName)
    {
        var file = markName switch
        {
            "joker" => "ui_joker_mask",
            "winning" => "ui_winning_mark",
            "discard" => "ui_sign_discard",
            "any" => "ui_card_any",
            "hand" => "ui_sign_hand_card",
            _ => throw new ArgumentException($"unknown mark '{markName}'", nameof(markName)),
        };

        return $"art/cards/marks/{file}.png";
    }

    /// <summary>头像路径；编号 1–18，越界钳制回 1。</summary>
    public static string AvatarPath(ushort avatarId)
    {
        var id = avatarId is >= MinAvatarId and <= MaxAvatarId ? avatarId : MinAvatarId;
        return $"art/avatars/avatar{id:D2}.png";
    }
}
