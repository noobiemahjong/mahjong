using System.Text.Json.Serialization;
using Mahjong.Session.Network.Discovery;

namespace Mahjong.Session.Settings;

/// <summary>
/// 客户端玩家设置与档案：音频开关/音量、牌名与技能语音性别、昵称与头像。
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
public sealed record ClientSettingsData(
    bool SoundOn = true,
    bool MusicOn = true,
    float MasterVolume = 0.8f,
    float SfxVolume = 0.8f,
    string VoiceGender = ClientSettingsData.FemaleVoice,
    string PlayerName = ClientSettingsData.DefaultPlayerName,
    ushort AvatarId = ClientSettingsData.MinAvatarId,
    int LanGamePort = ClientSettingsData.DefaultLanGamePort,
    int LanDiscoveryPort = ClientSettingsData.DefaultLanDiscoveryPort)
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
    /// 昵称去首尾空白、空串回退缺省、超长截断；头像越界回退 1。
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

        return this with
        {
            MasterVolume = Clamp01(MasterVolume, defaults.MasterVolume),
            SfxVolume = Clamp01(SfxVolume, defaults.SfxVolume),
            VoiceGender = gender,
            PlayerName = name,
            AvatarId = AvatarId is >= MinAvatarId and <= MaxAvatarId ? AvatarId : MinAvatarId,
            LanGamePort = LanGamePort is >= MinPort and <= MaxPort ? LanGamePort : DefaultLanGamePort,
            LanDiscoveryPort = LanDiscoveryPort is >= MinPort and <= MaxPort ? LanDiscoveryPort : DefaultLanDiscoveryPort,
        };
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
