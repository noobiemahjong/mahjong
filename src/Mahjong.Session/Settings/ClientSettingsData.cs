using System.Text.Json.Serialization;
using Mahjong.Core.Bot;
using Mahjong.Core.Content;
using Mahjong.Core.Rules;
using Mahjong.Session.Network.Discovery;

namespace Mahjong.Session.Settings;

/// <summary>
/// 客户端玩家设置与档案：音频开关/音量、牌名与技能语音性别、昵称与头像、上次选择的玩法规则。
/// 任何来源（磁盘、滑条、输入框）的值都应经 <see cref="Normalize"/> 后再使用或落盘。
/// </summary>
/// <param name="SoundOn">音效总线是否开启。</param>
/// <param name="MusicOn">音乐总线是否开启。</param>
/// <param name="MasterVolume">主音量，线性 0–1。</param>
/// <param name="SfxVolume">音效音量，线性 0–1。</param>
/// <param name="VoiceGender">语音性别，<c>female</c> 或 <c>male</c>。</param>
/// <param name="PlayerName">昵称，1–16 字符。</param>
/// <param name="AvatarId">头像编号 1–18。</param>
/// <param name="LanGamePort">局域网 TCP 游戏端口，1–65535。</param>
/// <param name="LanDiscoveryPort">局域网 UDP 发现端口，1–65535。</param>
/// <param name="MatchJokerMode">玩法鬼牌模式（0=无鬼，1=固定，2=翻鬼）。</param>
/// <param name="MatchJokerTypeId">固定鬼牌牌种 id（默认红中 31，可选白板 33）。</param>
/// <param name="MatchTilePool">牌池模式（0=常规136，1=无风箭108/112）。</param>
/// <param name="MatchTotalRounds">总局数（4/8/16，默认 8）。</param>
/// <param name="MatchHorseCount">翻马张数（0/2/4/6/8，默认 4）。</param>
/// <param name="PublicServerUrl">公网服务器 HTTP 地址（支持 host:port 或 http(s)://host[:port]，空串表示未配置）。</param>
/// <param name="PublicServerUrlCustomized">玩家是否曾显式修改或清空过公网服务器地址；为 true 时不再注入构建期默认地址。</param>
/// <param name="MatchBotDifficulty">Bot 策略难度（0=简单，1=普通，2=困难，默认普通）。</param>
/// <param name="TileSkin">牌背皮肤目录名（<c>cobalt</c> 青花蓝或 <c>inkgreen</c> 墨玉绿）。</param>
public sealed record ClientSettingsData(
    bool SoundOn = true,
    bool MusicOn = true,
    float MasterVolume = 0.8f,
    float SfxVolume = 0.8f,
    string VoiceGender = ClientSettingsData.FemaleVoice,
    string PlayerName = ClientSettingsData.DefaultPlayerName,
    ushort AvatarId = ClientSettingsData.MinAvatarId,
    int LanGamePort = ClientSettingsData.DefaultLanGamePort,
    int LanDiscoveryPort = ClientSettingsData.DefaultLanDiscoveryPort,
    byte MatchJokerMode = (byte)JokerMode.FixedType,
    ushort MatchJokerTypeId = MatchRules.RedDragonTypeId,
    byte MatchTilePool = (byte)TilePoolMode.Standard136,
    byte MatchTotalRounds = MatchRules.DefaultTotalRounds,
    int MatchHorseCount = MatchRules.DefaultHorseCount,
    string PublicServerUrl = "",
    bool PublicServerUrlCustomized = false,
    byte MatchBotDifficulty = (byte)BotDifficulty.Normal,
    string TileSkin = TileArtPaths.DefaultSkin)
{
    /// <summary>女声。</summary>
    public const string FemaleVoice = "female";

    /// <summary>男声。</summary>
    public const string MaleVoice = "male";

    /// <summary>昵称缺省值与空串回退值。</summary>
    public const string DefaultPlayerName = "玩家";

    /// <summary>昵称最大字符数。</summary>
    public const int MaxPlayerNameLength = 16;

    /// <summary>头像编号下界（含）。</summary>
    public const ushort MinAvatarId = 1;

    /// <summary>头像编号上界（含）。</summary>
    public const ushort MaxAvatarId = 18;

    /// <summary>局域网 TCP 游戏端口默认值。</summary>
    public const int DefaultLanGamePort = 5001;

    /// <summary>局域网 UDP 发现端口默认值。</summary>
    public const int DefaultLanDiscoveryPort = DiscoveryOptions.DefaultDiscoveryPort;

    /// <summary>端口号下界（含）。</summary>
    public const int MinPort = 1;

    /// <summary>端口号上界（含）。</summary>
    public const int MaxPort = 65535;

    /// <summary>
    /// 返回规范化副本：音量钳制 0–1（NaN 回退缺省）；性别只留 female/male；
    /// 昵称去首尾空白、空串回退缺省、超长截断；头像越界回退 1；玩法参数钳制到预设合法集合。
    /// </summary>
    public ClientSettingsData Normalize()
    {
        var defaults = new ClientSettingsData();
        string gender = VoiceGender is MaleVoice or FemaleVoice ? VoiceGender : FemaleVoice;
        string name = (PlayerName ?? string.Empty).Trim();
        if (name.Length == 0)
        {
            name = DefaultPlayerName;
        }
        else if (name.Length > MaxPlayerNameLength)
        {
            name = name[..MaxPlayerNameLength];
            // 截断不得劈开代理对。
            if (char.IsHighSurrogate(name[^1]))
            {
                name = name[..^1];
            }
        }

        byte jokerMode = MatchJokerMode <= (byte)JokerMode.FlipIndicator ? MatchJokerMode : (byte)JokerMode.FixedType;
        ushort jokerTypeId = MatchJokerTypeId < MatchRules.TotalTileTypeCount ? MatchJokerTypeId : MatchRules.RedDragonTypeId;
        byte tilePool = MatchTilePool <= (byte)TilePoolMode.NoHonors108 ? MatchTilePool : (byte)TilePoolMode.Standard136;
        byte totalRounds = MatchTotalRounds is 4 or 8 or 16 ? MatchTotalRounds : MatchRules.DefaultTotalRounds;
        int horseCount = MatchHorseCount is 0 or 2 or 4 or 6 or 8 ? MatchHorseCount : MatchRules.DefaultHorseCount;
        byte botDifficulty = MatchBotDifficulty <= (byte)BotDifficulty.Hard ? MatchBotDifficulty : (byte)BotDifficulty.Normal;
        string tileSkin = TileArtPaths.IsKnownSkin(TileSkin) ? TileSkin : TileArtPaths.DefaultSkin;

        return this with
        {
            MasterVolume = Clamp01(MasterVolume, defaults.MasterVolume),
            SfxVolume = Clamp01(SfxVolume, defaults.SfxVolume),
            VoiceGender = gender,
            PlayerName = name,
            AvatarId = AvatarId is >= MinAvatarId and <= MaxAvatarId ? AvatarId : MinAvatarId,
            LanGamePort = LanGamePort is >= MinPort and <= MaxPort ? LanGamePort : DefaultLanGamePort,
            LanDiscoveryPort = LanDiscoveryPort is >= MinPort and <= MaxPort ? LanDiscoveryPort : DefaultLanDiscoveryPort,
            MatchJokerMode = jokerMode,
            MatchJokerTypeId = jokerTypeId,
            MatchTilePool = tilePool,
            MatchTotalRounds = totalRounds,
            MatchHorseCount = horseCount,
            PublicServerUrl = NormalizePublicServerUrl(PublicServerUrl),
            MatchBotDifficulty = botDifficulty,
            TileSkin = tileSkin,
        };
    }

    /// <summary>规范化公网服务器地址；非法或空白返回空串。</summary>
    public static string NormalizePublicServerUrl(string? raw) =>
        TryNormalizePublicServerUrl(raw, out string normalized) ? normalized : string.Empty;

    /// <summary>
    /// 在玩家尚未显式修改或配置公网地址时应用构建期默认地址；已自定义（含显式清空）或已有非空地址时保持不变。
    /// </summary>
    public ClientSettingsData WithDefaultPublicServerUrl(string? defaultUrl)
    {
        string normalized = NormalizePublicServerUrl(defaultUrl);
        if (normalized.Length == 0 || PublicServerUrlCustomized || !string.IsNullOrEmpty(PublicServerUrl))
        {
            return this;
        }

        return this with { PublicServerUrl = normalized };
    }

    /// <summary>尝试规范化公网服务器地址：支持 <c>host:port</c> 与 <c>http(s)://host[:port]</c>；空白合法且返回空串。</summary>
    public static bool TryNormalizePublicServerUrl(string? raw, out string normalized)
    {
        normalized = string.Empty;
        if (string.IsNullOrWhiteSpace(raw))
        {
            return true;
        }

        string candidate = raw.Trim();
        if (!candidate.Contains("://", StringComparison.Ordinal))
        {
            if (candidate.EndsWith(':'))
            {
                return false;
            }

            candidate = "http://" + candidate;
        }

        candidate = candidate.TrimEnd('/');
        if (!Uri.TryCreate(candidate, UriKind.Absolute, out Uri? uri)
            || (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps)
            || string.IsNullOrWhiteSpace(uri.Host))
        {
            return false;
        }

        string authority = uri.IsDefaultPort ? uri.Host : $"{uri.Host}:{uri.Port}";
        string path = uri.AbsolutePath.TrimEnd('/');
        normalized = $"{uri.Scheme}://{authority}{path}";
        return true;
    }

    /// <summary>还原上次选择的玩法规则。</summary>
    public MatchRules ToMatchRules()
    {
        ClientSettingsData norm = Normalize();
        JokerRule joker = (JokerMode)norm.MatchJokerMode switch
        {
            JokerMode.FixedType => new JokerRule(JokerMode.FixedType, MatchRules.TileTypeFromId(norm.MatchJokerTypeId)),
            JokerMode.FlipIndicator => new JokerRule(JokerMode.FlipIndicator, null),
            _ => new JokerRule(JokerMode.None, null),
        };
        return new MatchRules(joker, (TilePoolMode)norm.MatchTilePool, norm.MatchTotalRounds, norm.MatchHorseCount, (BotDifficulty)norm.MatchBotDifficulty);
    }

    /// <summary>返回写入指定玩法规则后的设置副本。</summary>
    public ClientSettingsData WithMatchRules(MatchRules rules)
    {
        ArgumentNullException.ThrowIfNull(rules);
        rules.Validate();
        ushort jokerTypeId = rules.Joker.Mode == JokerMode.FixedType && rules.Joker.Type is { } jt
            ? jt.Id
            : MatchRules.RedDragonTypeId;
        return (this with
        {
            MatchJokerMode = (byte)rules.Joker.Mode,
            MatchJokerTypeId = jokerTypeId,
            MatchTilePool = (byte)rules.TilePool,
            MatchTotalRounds = rules.TotalRounds,
            MatchHorseCount = rules.HorseCount,
            MatchBotDifficulty = (byte)rules.BotDifficulty,
        }).Normalize();
    }

    private static float Clamp01(float value, float fallback) =>
        float.IsNaN(value) ? fallback : Math.Clamp(value, 0f, 1f);
}

/// <summary>设置文件的源生成 JSON 上下文（AOT 安全，无反射序列化）。</summary>
[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase, WriteIndented = true)]
[JsonSerializable(typeof(ClientSettingsData))]
internal sealed partial class ClientSettingsJsonContext : JsonSerializerContext
{
}
