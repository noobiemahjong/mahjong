namespace Mahjong.Session.Network.Discovery;

/// <summary>
/// 发现列表的原因键与中文文案：键是稳定标识，文案是随包字面量。
/// 缺键返回空串（调用方按「无提示」处理）；本类型不持有字体、颜色与素材路径。
/// </summary>
public static class RoomTexts
{
    /// <summary>协议版本不一致的原因键；对应握手 <c>Reject(reason=0)</c>。</summary>
    public const string IncompatibleProtocolKey = "incompatible.protocol";

    /// <summary>规则版本不一致的原因键；对应握手 <c>Reject(reason=1)</c>。</summary>
    public const string IncompatibleRulesKey = "incompatible.rules";

    /// <summary>内容哈希不一致的原因键；对应握手 <c>Reject(reason=2)</c>。</summary>
    public const string IncompatibleContentKey = "incompatible.content";

    /// <summary>房间已满的状态键；对应握手 <c>Reject(reason=3)</c>。</summary>
    public const string StatusFullKey = "status.full";

    /// <summary>房间需要密码的状态键；对应握手 <c>Reject(reason=4)</c>。</summary>
    public const string StatusPasswordKey = "status.password";

    /// <summary>房间在对局中的状态键；握手没有对应原因码。</summary>
    public const string StatusPlayingKey = "status.playing";

    /// <summary>按键取中文文案。</summary>
    /// <param name="key">原因键或状态键；空串、null 与未知键都返回空串。</param>
    /// <returns>中文文案；没有对应文案时返回空串，不返回 null。</returns>
    public static string For(string key) => key switch
    {
        IncompatibleProtocolKey => "协议版本不一致，无法加入",
        IncompatibleRulesKey => "规则版本不一致，无法加入",
        IncompatibleContentKey => "内容版本不一致，无法加入",
        StatusFullKey => "房间已满",
        StatusPasswordKey => "需要密码",
        StatusPlayingKey => "对局进行中",
        _ => "",
    };
}
