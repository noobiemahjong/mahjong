using Mahjong.Core.Rules;

namespace Mahjong.Core.Content;

/// <summary>牌面贴图的姿态；决定取立牌/倒牌/牌背哪一张底图。</summary>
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
/// 客户端美术路径映射（方案 B：牌底 / 牌面分离）：
/// 牌底按皮肤目录与（相对座位、姿态）选取；牌面按逻辑牌种选取；
/// 纯字符串与纯枚举计算，不触碰磁盘、不引用 Godot；Godot 侧按 <c>res://content/</c> 前缀加载。
/// </summary>
public static class TileArtPaths
{
    /// <summary>相对座位个数（0 己方下、1 右、2 上、3 左）。</summary>
    public const int RelativeSeatCount = 4;

    /// <summary>墨玉绿牌底皮肤目录名。</summary>
    public const string InkGreenSkin = "inkgreen";

    /// <summary>青花蓝牌底皮肤目录名。</summary>
    public const string CobaltSkin = "cobalt";

    /// <summary>默认牌底皮肤目录名（墨玉绿）。</summary>
    public const string DefaultSkin = InkGreenSkin;

    /// <summary>判断皮肤名是否在内置可用集合内。</summary>
    public static bool IsKnownSkin(string? skin) =>
        skin is InkGreenSkin or CobaltSkin;

    /// <summary>头像编号下界（含）。</summary>
    public const ushort MinAvatarId = 1;

    /// <summary>头像编号上界（含）。</summary>
    public const ushort MaxAvatarId = 18;

    /// <summary>是否为牌背姿态。</summary>
    public static bool IsBackPose(TileSpritePose pose) =>
        pose is TileSpritePose.BackStanding or TileSpritePose.BackFlat;

    /// <summary>
    /// 把牌种映射为贴图文件名里的两位编码：11–19 万、21–29 筒、31–39 条、41–44 风、51–53 箭。
    /// </summary>
    /// <param name="type">逻辑牌种；花色必须是五种已知花色之一。</param>
    /// <returns>两位十进制编码。</returns>
    /// <exception cref="ArgumentOutOfRangeException">花色未知或 rank 超出该花色上限。</exception>
    public static int ToLegacyCode(TileType type)
    {
        var (tens, maxRank) = type.Suit switch
        {
            SuitType.Character => (1, 9),
            SuitType.Dot => (2, 9),
            SuitType.Bamboo => (3, 9),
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
    /// 空白牌底路径，相对 <c>content/</c>，分隔符为 <c>/</c>。
    /// 左右家倒牌采用横置 2.5D 底图（翡翠底座朝向屏幕下方），立牌背面区分左/右/对家透视。
    /// </summary>
    /// <param name="relativeSeat">相对座位 0–3。</param>
    /// <param name="pose">姿态。</param>
    /// <param name="skin">皮肤目录名，默认 <see cref="DefaultSkin"/>。</param>
    /// <exception cref="ArgumentOutOfRangeException">座位或姿态非法。</exception>
    /// <exception cref="ArgumentException">皮肤名为空或全空白。</exception>
    public static string BasePath(byte relativeSeat, TileSpritePose pose, string skin = DefaultSkin)
    {
        ValidateSeatAndPose(relativeSeat, pose);
        ArgumentException.ThrowIfNullOrWhiteSpace(skin);

        var file = (relativeSeat, pose) switch
        {
            (0, TileSpritePose.Standing) => "standing_0",
            (0 or 2, TileSpritePose.Flat) or (2, TileSpritePose.Standing) => "flat_v",
            (0, TileSpritePose.BackStanding or TileSpritePose.BackFlat) or (2, TileSpritePose.BackFlat) => "back_flat_v",
            (2, TileSpritePose.BackStanding) => "back_standing_top",
            (1, TileSpritePose.BackStanding) => "back_standing_right",
            (3, TileSpritePose.BackStanding) => "back_standing_left",
            (1 or 3, TileSpritePose.BackFlat) => "back_flat_h",
            (1 or 3, TileSpritePose.Standing or TileSpritePose.Flat) => "flat_h",
            _ => throw new ArgumentOutOfRangeException(nameof(pose), pose, "unknown pose"),
        };

        return $"art/cards/bases/{skin}/{file}.png";
    }

    /// <summary>透明浮雕牌面路径，相对 <c>content/</c>。</summary>
    /// <param name="type">逻辑牌种。</param>
    public static string FacePath(TileType type)
    {
        var code = ToLegacyCode(type).ToString("D2", System.Globalization.CultureInfo.InvariantCulture);
        return $"art/cards/faces/{code}.png";
    }

    /// <summary>
    /// 合成时牌面旋转的四分之一圈数：右家正面逆时针 90°（<c>-1</c>），左家正面顺时针 90°（<c>+1</c>），其余 <c>0</c>。
    /// </summary>
    public static int FaceRotationQuarterTurns(byte relativeSeat, TileSpritePose pose)
    {
        ValidateSeatAndPose(relativeSeat, pose);

        return (relativeSeat, pose) switch
        {
            (1, TileSpritePose.Standing or TileSpritePose.Flat) => -1,
            (3, TileSpritePose.Standing or TileSpritePose.Flat) => 1,
            _ => 0,
        };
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

    private static void ValidateSeatAndPose(byte relativeSeat, TileSpritePose pose)
    {
        if (relativeSeat >= RelativeSeatCount)
        {
            throw new ArgumentOutOfRangeException(nameof(relativeSeat), relativeSeat, "relative seat must be 0..3");
        }

        if (pose is not (TileSpritePose.Standing or TileSpritePose.Flat or TileSpritePose.BackStanding or TileSpritePose.BackFlat))
        {
            throw new ArgumentOutOfRangeException(nameof(pose), pose, "unknown pose");
        }
    }
}
