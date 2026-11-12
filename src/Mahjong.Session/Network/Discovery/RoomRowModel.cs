namespace Mahjong.Session.Network.Discovery;

/// <summary>
/// 房间列表一行的展示模型：<see cref="RoomCandidate"/> 的展示子集，加上状态文案与可加入判定。
/// 视图层只读它渲染；构造不读时钟、不访问网络。
/// </summary>
/// <param name="RoomName">行标题：房间名。</param>
/// <param name="HostName">房主名。</param>
/// <param name="Players">已加入人数。</param>
/// <param name="MaxPlayers">座位数上限。</param>
/// <param name="ProtocolVersion">协议版本，供版本列展示。</param>
/// <param name="RulesVersion">规则版本，供版本列展示。</param>
/// <param name="HasPassword">是否设了密码，供锁标记展示。</param>
/// <param name="IsPlaying">是否在对局中，供状态列展示。</param>
/// <param name="StatusText">状态文案（来自 <see cref="RoomTexts"/>）；没有提示时为空串。</param>
/// <param name="CanJoin">是否允许点「加入」；不兼容、对局中、已满、需要密码任一成立时为 false。</param>
public sealed record RoomRowModel(
    string RoomName,
    string HostName,
    byte Players,
    byte MaxPlayers,
    ushort ProtocolVersion,
    ushort RulesVersion,
    bool HasPassword,
    bool IsPlaying,
    string StatusText,
    bool CanJoin)
{
    /// <summary>
    /// 由候选构造行模型：状态文案按「版本不兼容 → 对局中 → 已满 → 需要密码」取第一个命中的键，都不命中时为空串；
    /// <see cref="CanJoin"/> 在上述任一条件成立或 <see cref="RoomCandidate.Compatible"/> 为 false 时为 false。
    /// </summary>
    /// <param name="candidate">发现结果或手动 IP 合成的候选；不得为 null。</param>
    /// <returns>行模型；密码房的可加入为 false，加入时另收密码。</returns>
    /// <exception cref="ArgumentNullException"><paramref name="candidate"/> 为 null。</exception>
    public static RoomRowModel FromCandidate(RoomCandidate candidate)
    {
        ArgumentNullException.ThrowIfNull(candidate);

        string status;
        if (!candidate.Compatible)
        {
            status = RoomTexts.For(candidate.IncompatibleReasonKey);
        }
        else if (candidate.IsPlaying)
        {
            status = RoomTexts.For(RoomTexts.StatusPlayingKey);
        }
        else if (candidate.Players >= candidate.MaxPlayers)
        {
            status = RoomTexts.For(RoomTexts.StatusFullKey);
        }
        else if (candidate.HasPassword)
        {
            status = RoomTexts.For(RoomTexts.StatusPasswordKey);
        }
        else
        {
            status = "";
        }

        bool canJoin = candidate.Compatible
            && !candidate.IsPlaying
            && candidate.Players < candidate.MaxPlayers
            && !candidate.HasPassword;

        return new RoomRowModel(
            candidate.RoomName,
            candidate.HostName,
            candidate.Players,
            candidate.MaxPlayers,
            candidate.ProtocolVersion,
            candidate.RulesVersion,
            candidate.HasPassword,
            candidate.IsPlaying,
            status,
            canJoin);
    }
}
