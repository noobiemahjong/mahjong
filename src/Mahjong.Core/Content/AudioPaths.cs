using Mahjong.Core.Rules;

namespace Mahjong.Core.Content;

/// <summary>背景音乐曲目。</summary>
public enum BgmKind : byte
{
    /// <summary>主界面。</summary>
    MainMenu = 0,

    /// <summary>房间/牌桌。</summary>
    Room = 1,
}

/// <summary>界面与牌桌音效。</summary>
public enum SfxKind : byte
{
    /// <summary>按钮点击。</summary>
    Button = 0,

    /// <summary>落牌。</summary>
    CardDown = 1,

    /// <summary>骰子。</summary>
    Dice = 2,

    /// <summary>打牌。</summary>
    Discard = 3,

    /// <summary>发牌。</summary>
    GameDeal = 4,

    /// <summary>选牌。</summary>
    SelectTile = 5,

    /// <summary>开局。</summary>
    Opening = 6,

    /// <summary>首轮跟庄横幅提示音（玉磬/金铃双音）。</summary>
    FollowDiscard = 7,

    /// <summary>十二张落地横幅提示音（惊堂木起拍+锋锐金鸣）。</summary>
    TwelveCards = 8,
}

/// <summary>技能语音。</summary>
public enum SkillVoiceKind : byte
{
    /// <summary>碰。</summary>
    Pong = 0,

    /// <summary>杠。</summary>
    Kong = 1,

    /// <summary>胡。</summary>
    Win = 2,
}

/// <summary>
/// 音轨路径映射：曲目/音效/牌名语音/技能语音 → 相对 <c>content/</c> 的路径。
/// 纯字符串计算，不触碰磁盘、不引用 Godot。
/// </summary>
public static class AudioPaths
{
    /// <summary>牌名语音的牌种数量（万 9 + 条 9 + 筒 9 + 风 4 + 箭 3）。</summary>
    public const int TileVoiceCount = 34;

    /// <summary>背景音乐路径。</summary>
    /// <exception cref="ArgumentOutOfRangeException">曲目未知。</exception>
    public static string Bgm(BgmKind kind) => kind switch
    {
        BgmKind.MainMenu => "audio/bgm/main_menu.mp3",
        BgmKind.Room => "audio/bgm/room.mp3",
        _ => throw new ArgumentOutOfRangeException(nameof(kind), kind, "unknown bgm"),
    };

    /// <summary>音效路径。</summary>
    /// <exception cref="ArgumentOutOfRangeException">音效未知。</exception>
    public static string Sfx(SfxKind kind) => kind switch
    {
        SfxKind.Button => "audio/sfx/button.mp3",
        SfxKind.CardDown => "audio/sfx/card_down.mp3",
        SfxKind.Dice => "audio/sfx/dice.mp3",
        SfxKind.Discard => "audio/sfx/discard.mp3",
        SfxKind.GameDeal => "audio/sfx/game_deal.mp3",
        SfxKind.SelectTile => "audio/sfx/select_mahjong.mp3",
        SfxKind.Opening => "audio/bgm/openning.mp3",
        SfxKind.FollowDiscard => "audio/sfx/follow_discard.wav",
        SfxKind.TwelveCards => "audio/sfx/twelve_cards.wav",
        _ => throw new ArgumentOutOfRangeException(nameof(kind), kind, "unknown sfx"),
    };

    /// <summary>
    /// 牌名语音序号：1–9 万、10–18 筒、19–27 条、28–31 东南西北、32–34 中发白。
    /// </summary>
    /// <exception cref="ArgumentOutOfRangeException">花色未知或 rank 越界。</exception>
    public static int TileVoiceIndex(TileType type)
    {
        // 与美术编码同源校验，保证花色与 rank 合法。
        _ = TileArtPaths.ToLegacyCode(type);
        return type.Suit switch
        {
            SuitType.Character => type.Rank,
            SuitType.Dot => 9 + type.Rank,
            SuitType.Bamboo => 18 + type.Rank,
            SuitType.Wind => 27 + type.Rank,
            _ => 31 + type.Rank,
        };
    }

    /// <summary>牌名语音路径；性别不是 male 时按 female 处理。</summary>
    public static string TileVoice(string gender, TileType type) =>
        $"audio/voice/{GenderFolder(gender)}/mahjong/{TileVoiceIndex(type)}.mp3";

    /// <summary>牌名语音路径（按序号 1–34）。</summary>
    /// <exception cref="ArgumentOutOfRangeException">序号越界。</exception>
    public static string TileVoice(string gender, int index)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(index, 1);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(index, TileVoiceCount);
        return $"audio/voice/{GenderFolder(gender)}/mahjong/{index}.mp3";
    }

    /// <summary>技能语音路径；胡牌对应 <c>SelfDrawn.mp3</c>。</summary>
    /// <exception cref="ArgumentOutOfRangeException">技能未知。</exception>
    public static string SkillVoice(string gender, SkillVoiceKind kind)
    {
        string file = kind switch
        {
            SkillVoiceKind.Pong => "Pong",
            SkillVoiceKind.Kong => "Kong",
            SkillVoiceKind.Win => "SelfDrawn",
            _ => throw new ArgumentOutOfRangeException(nameof(kind), kind, "unknown skill voice"),
        };
        return $"audio/voice/{GenderFolder(gender)}/skills/{file}.mp3";
    }

    private static string GenderFolder(string gender) => gender == "male" ? "male" : "female";
}
