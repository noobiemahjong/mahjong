using Mahjong.Core.Content;
using Mahjong.Core.Content.Tables;
using Mahjong.Session.Replay;

namespace Mahjong.Session.Network;

/// <summary>
/// 宿主组装输入：房间码、密码、缺省会话配置、内容与查表，加观战与握手超时参数（T-2 §1）。
/// 只承载取值，合法性由 <see cref="TcpSessionHost"/> 与大厅接线（U4）在各自边界校验。
/// </summary>
/// <param name="RoomCode">房间码；单房 LAN 可为空串。</param>
/// <param name="Password">房间密码；空串表示无密码。</param>
/// <param name="Template">缺省会话配置；为 null 时大厅按已加入座位派生 <see cref="SessionConfig"/>。</param>
/// <param name="Content">内容目录，创建会话时传给 <see cref="ISessionHostFactory"/>。</param>
/// <param name="Tables">查表，创建会话时传给 <see cref="ISessionHostFactory"/>。</param>
/// <param name="SpectatorLimit">观战人数上限，默认 8。</param>
/// <param name="OmniscientSpectator">是否允许全知观战，默认 false。</param>
/// <param name="HandshakeTimeoutSeconds">握手超时秒数，默认 5（protocol §2）。</param>
public sealed record TcpSessionHostOptions(
    string RoomCode,
    string Password,
    SessionConfig? Template,
    ContentCatalog Content,
    TableCatalog Tables,
    int SpectatorLimit = 8,
    bool OmniscientSpectator = false,
    int HandshakeTimeoutSeconds = 5);

/// <summary>
/// 会话工厂：签名对齐 <see cref="LocalSessionFactory.Create"/>，宿主只经它创建会话，
/// 不自行装配内容、查表与随机源；工厂不调用 <see cref="GameSession.Start"/>。
/// </summary>
public interface ISessionHostFactory
{
    /// <summary>创建未启动的会话。</summary>
    /// <param name="config">会话配置。</param>
    /// <param name="content">内容目录。</param>
    /// <param name="tables">查表。</param>
    /// <param name="seed">随机种子。</param>
    /// <param name="recorder">可选回放录制器；null 表示不录制。</param>
    /// <param name="replayId">回放 id；随录制器装配。</param>
    /// <returns>未启动的会话。</returns>
    GameSession Create(SessionConfig config, ContentCatalog content, TableCatalog tables, ulong seed, ReplayRecorder? recorder, string replayId);
}
