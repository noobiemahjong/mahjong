using Mahjong.Core.Protocol;

namespace Mahjong.Session.Network;

/// <summary>
/// 握手拒绝原因统一文案与分类（protocol §2：0–7），供大厅、牌桌重连与公网房间界面复用。
/// </summary>
public static class RejectReasonTexts
{
    /// <summary>返回拒绝原因 <paramref name="reason"/> 对应的中文提示文案。</summary>
    public static string Describe(byte reason) => reason switch
    {
        RejectReasons.Protocol => "协议版本不匹配，请升级客户端。",
        RejectReasons.Rules => "规则版本不匹配，请升级客户端。",
        RejectReasons.Content => "资源版本不匹配，请升级客户端。",
        RejectReasons.RoomFull => "房间已满，无法加入。",
        RejectReasons.Password => "房间密码错误。",
        RejectReasons.TokenInvalid => "座位凭证已失效，无法重连。",
        RejectReasons.RoomNotFound => "房间不存在或已关闭。",
        RejectReasons.SpectatorFull => "观战席已满，无法进入。",
        _ => "连接被拒绝（原因 " + reason.ToString() + "）。",
    };

    /// <summary>判断拒绝原因是否属于版本三元组不匹配（0 协议 / 1 规则 / 2 内容）。</summary>
    public static bool IsVersionMismatch(byte reason) =>
        reason is RejectReasons.Protocol or RejectReasons.Rules or RejectReasons.Content;
}
