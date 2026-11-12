using System.Net;

namespace Mahjong.Session.Network.Discovery;

/// <summary>
/// 一轮发现收到的一个房间：应答全字段 + 来源端点 + 版本门控结果，构造后不可变。
/// 下游用 <paramref name="EndPoint"/> 连接、<paramref name="RoomCode"/> 回填握手，不重新解析报文。
/// </summary>
/// <param name="EndPoint">主端点（IP 与端口）：等于 <c>EndPoints[0]</c>，用于排序与单播复探。</param>
/// <param name="RoomCode">房间码；单房为空串。</param>
/// <param name="RoomName">房间名，由应答的 UTF-8 字节解码。</param>
/// <param name="HostName">房主名，由应答的 UTF-8 字节解码。</param>
/// <param name="Players">应答里的已加入玩家数。</param>
/// <param name="MaxPlayers">应答里的座位数上限。</param>
/// <param name="GamePort">应答里的对局 TCP 端口。</param>
/// <param name="ProtocolVersion">应答里的协议版本。</param>
/// <param name="RulesVersion">应答里的规则版本。</param>
/// <param name="ContentHash">应答里的内容哈希原始 32 字节，已从接收缓冲复制。</param>
/// <param name="TickRate">应答里的逻辑 tick 率。</param>
/// <param name="HasPassword">应答 flags 的 bit0。</param>
/// <param name="IsPlaying">应答 flags 的 bit1。</param>
/// <param name="Compatible">版本三元组是否与本地一致；解析时算好，满员/密码/对局中不影响它。</param>
/// <param name="IncompatibleReasonKey">不兼容时的原因键（<see cref="RoomTexts"/> 的三个 incompatible 键之一）；兼容时为空串。</param>
/// <param name="LastSeenTimestamp">收到应答时的 <c>TimeProvider.GetTimestamp()</c>，用于过期合并。</param>
public sealed record RoomCandidate(
    IPEndPoint EndPoint,
    string RoomCode,
    string RoomName,
    string HostName,
    byte Players,
    byte MaxPlayers,
    ushort GamePort,
    ushort ProtocolVersion,
    ushort RulesVersion,
    ReadOnlyMemory<byte> ContentHash,
    byte TickRate,
    bool HasPassword,
    bool IsPlaying,
    bool Compatible,
    string IncompatibleReasonKey,
    long LastSeenTimestamp)
{
    /// <summary>
    /// 房间身份的 16 字节原始值，与应答里的 roomId 逐字节一致。
    /// 解析路径必须设置；同一房间的多个来源端点共享同一值，聚合以它为键；不透明、不展示。
    /// </summary>
    public ReadOnlyMemory<byte> RoomId { get; init; }

    /// <summary>
    /// 本轮收到的该房间全部来源端点，去重后按地址字节与端口升序排列；解析路径必须设置且非空，<see cref="EndPoint"/> 是排序首个。
    /// 下游按此顺序依次尝试连接，首个成功即定；手动输入的候选由客户端以单个端点与本机生成的 16 字节 roomId 构造。
    /// </summary>
    public IReadOnlyList<IPEndPoint> EndPoints { get; init; } = Array.Empty<IPEndPoint>();
}
