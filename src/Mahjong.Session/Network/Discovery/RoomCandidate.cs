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

    /// <summary>
    /// 可选的 WebSocket 游戏端点（<c>ws://</c> 或 <c>wss://</c>）；非空时 <c>RoomJoinClient</c> 优先走该 URI
    /// 并跳过 IP 预解析，以保留域名供 TLS SNI 与反代路由使用。
    /// </summary>
    public Uri? WebSocketUri { get; init; }

    /// <summary>本地候选（房主自加入）的展示用房间名：没有发现应答，只用于列表文案。</summary>
    private const string LocalRoomName = "本地房间";

    /// <summary>本地候选（房主自加入）的展示用房主名。</summary>
    private const string LocalHostName = "房主";

    /// <summary>本地候选的座位数上限，与房主会话模板一致。</summary>
    private const byte LocalMaxPlayers = 4;

    /// <summary>本地候选的房间身份字节数；T-1 的应答字段与手动候选同为 16。</summary>
    private const int RoomIdByteLength = 16;

    /// <summary>
    /// 房主自加入用的本地候选：伪造一条发现应答，让同一进程内的 <c>NetworkLobby</c> 走与远端完全相同的加入路径。
    /// 端点只有一个，房间身份随机 16 字节且只在本进程生命周期内一致；版本三元组按本机常量填，
    /// <see cref="Compatible"/> 恒 true（自加入不做版本门控）。
    /// </summary>
    /// <param name="endPoint">本机宿主监听端点。</param>
    /// <param name="roomCode">房主码；回填 Hello 的 roomCode。</param>
    /// <param name="contentHash">内容哈希 32 字节；握手用，不参与兼容判定。</param>
    /// <param name="protocolVersion">本机协议版本。</param>
    /// <param name="rulesVersion">本机规则版本。</param>
    /// <param name="tickRate">房主逻辑 tick 率。</param>
    /// <returns>可直接交给 <c>RoomJoinClient</c> 的本地候选。</returns>
    /// <exception cref="ArgumentNullException"><paramref name="endPoint"/> 或 <paramref name="roomCode"/> 为 null。</exception>
    public static RoomCandidate CreateLocal(
        IPEndPoint endPoint,
        string roomCode,
        ReadOnlyMemory<byte> contentHash,
        ushort protocolVersion,
        ushort rulesVersion,
        byte tickRate)
    {
        ArgumentNullException.ThrowIfNull(endPoint);
        ArgumentNullException.ThrowIfNull(roomCode);

        return new RoomCandidate(
            endPoint,
            roomCode,
            LocalRoomName,
            LocalHostName,
            0,
            LocalMaxPlayers,
            (ushort)endPoint.Port,
            protocolVersion,
            rulesVersion,
            contentHash,
            tickRate,
            false,
            false,
            true,
            string.Empty,
            TimeProvider.System.GetTimestamp())
        {
            RoomId = Mahjong.Core.Crypto.EntropySource.GetBytes(RoomIdByteLength),
            EndPoints = new[] { endPoint },
        };
    }
}
