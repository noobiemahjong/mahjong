using Mahjong.Core.Bot;
using Mahjong.Core.Content;
using Mahjong.Core.Content.Tables;
using Mahjong.Core.Rules;
using Mahjong.Session.Sync;

namespace Mahjong.Session.Network;

/// <summary>
/// 宿主组装输入：房间码、密码、缺省会话配置、内容与查表，加观战与握手超时参数。
/// 只承载取值，合法性由 <see cref="TcpSessionHost"/> 与大厅接线在各自边界校验。
/// </summary>
/// <param name="RoomCode">房间码；单房 LAN 可为空串。</param>
/// <param name="Password">房间密码；空串表示无密码。</param>
/// <param name="Template">缺省会话配置；为 null 时大厅按已加入座位派生 <see cref="SessionConfig"/>。</param>
/// <param name="Content">内容目录，创建会话时传给 <see cref="ISessionHostFactory"/>。</param>
/// <param name="Tables">查表，创建会话时传给 <see cref="ISessionHostFactory"/>。</param>
/// <param name="SpectatorLimit">观战人数上限，默认 8。</param>
/// <param name="OmniscientSpectator">是否允许全知观战，默认 false。</param>
/// <param name="HandshakeTimeoutSeconds">握手超时秒数，默认 5。</param>
/// <param name="ReturnToLobbyOnGameEnd">终局后是否保持房间与连接并复位为 Waiting 大厅，默认 false。</param>
/// <param name="ReassignHostOnLeave">Waiting 期房主离开时是否自动顺延给下一个已加入座位，默认 false。</param>
/// <param name="ReplayHook">可选全景回放录制挂接器；为 null 时不落盘回放。</param>
/// <param name="EnablePresentationPacing">是否启用服务端非阻塞表现节奏停顿（发牌/碰杠/横幅），默认 false。</param>
public sealed record TcpSessionHostOptions(
    string RoomCode,
    string Password,
    SessionConfig? Template,
    ContentCatalog Content,
    TableCatalog Tables,
    int SpectatorLimit = 8,
    bool OmniscientSpectator = false,
    int HandshakeTimeoutSeconds = 5,
    bool ReturnToLobbyOnGameEnd = false,
    bool ReassignHostOnLeave = false,
    ISessionReplayHook? ReplayHook = null,
    bool EnablePresentationPacing = false);

/// <summary>
/// 会话全景回放录制挂接接缝：宿主在开局创建会话时调用 <see cref="BeginRecording"/>，
/// 在正常终局或中断关房时释放录制器并触发 <c>onSessionClosed(completed)</c>。
/// </summary>
public interface ISessionReplayHook
{
    /// <summary>为新会话开启全景回放录制；返回 null 表示本次不录制。</summary>
    ISyncRecorder? BeginRecording(
        string roomCode,
        SessionConfig config,
        ContentCatalog content,
        ulong seed,
        IReadOnlyList<string> seatNames,
        out string replayId,
        out Action<bool> onSessionClosed,
        IReadOnlyList<string>? seatVoiceGenders = null);
}

/// <summary>
/// 同构权威会话工厂：宿主只经它创建未启动的 <see cref="GameSession"/>，
/// 不自行装配内容、查表与随机源；工厂不调用 <see cref="GameSession.Start"/>。
/// </summary>
public interface ISessionHostFactory
{
    /// <summary>创建未启动的同构权威会话。</summary>
    /// <param name="config">会话配置。</param>
    /// <param name="content">内容目录。</param>
    /// <param name="tables">查表。</param>
    /// <param name="seed">随机种子。</param>
    /// <param name="recorder">可选全景同步流录制器；null 表示不录制。</param>
    /// <param name="replayId">回放 id；随录制器装配。</param>
    /// <returns>未启动的同构权威会话。</returns>
    GameSession Create(
        SessionConfig config,
        ContentCatalog content,
        TableCatalog tables,
        ulong seed,
        ISyncRecorder? recorder,
        string replayId);

    /// <summary>创建未启动的同构权威会话并可选挂接表现层接收器。</summary>
    GameSession Create(
        SessionConfig config,
        ContentCatalog content,
        TableCatalog tables,
        ulong seed,
        ISyncRecorder? recorder,
        string replayId,
        IPresentationSink? presentation) =>
        Create(config, content, tables, seed, recorder, replayId);
}

/// <summary>
/// 联机权威会话默认装配根：为真人座装配 <see cref="RemotePlayerProxy"/>、为 Bot 座装配 <see cref="BotPlayerProxy"/>，
/// 返回未启动的 <see cref="GameSession"/>。
/// </summary>
public static class NetworkSessionFactory
{
    /// <summary>创建未启动的联机同构权威会话。</summary>
    public static GameSession Create(
        SessionConfig config,
        ContentCatalog content,
        TableCatalog tables,
        ulong seed,
        ISyncRecorder? recorder = null,
        string replayId = "",
        IBotPolicy? botPolicy = null,
        IPresentationSink? presentation = null)
    {
        ArgumentNullException.ThrowIfNull(config);
        ArgumentNullException.ThrowIfNull(content);
        ArgumentNullException.ThrowIfNull(tables);

        MatchRules rules = config.Rules ?? MatchRules.FromContent(content);
        rules.Validate();
        var wins = new WinChecker(tables);
        TileType initialJoker = rules.Joker.Mode == JokerMode.FixedType && rules.Joker.Type.HasValue
            ? rules.Joker.Type.GetValueOrDefault()
            : default;
        var initialVerifier = new CardAndSkillVerifier(wins, initialJoker);
        GameSession? session = null;
        IBotPolicy resolvedPolicy = botPolicy ?? new TableBotPolicy(
            tables,
            wins,
            initialVerifier,
            initialJoker,
            verifierProvider: () => session is null ? initialVerifier : session.Verifier,
            isTileTypeInPool: rules.IsTileTypeInPool,
            difficulty: rules.BotDifficulty);
        Func<PlayerState, Tile, bool> robbingKongPredicate =
            LocalUiPlayerProxy.CreateRobbingKongPredicate(wins, () => session is null ? initialJoker : session.CurrentJoker);
        var rng = new Pcg32(seed);
        var hub = new SyncStreamHub();
        var channel = new AuthoritySyncChannel(hub);

        bool[] humanSeats = ResolveHumanSeats(config);
        Func<long> tickProvider = () => session is null ? 0 : session.CurrentStepTick;

        IPlayerProxy[] proxies = new IPlayerProxy[GameState.PlayerCount];
        for (byte seat = 0; seat < GameState.PlayerCount; seat++)
        {
            proxies[seat] = humanSeats[seat]
                ? new RemotePlayerProxy(seat)
                : new BotPlayerProxy(seat, resolvedPolicy, config.TickRate, tickProvider, robbingKongPredicate);
        }

        session = new GameSession(
            config,
            content,
            wins,
            rng,
            channel,
            proxies,
            presentation: presentation,
            streamHub: hub,
            replayId: replayId,
            traceRecorder: null,
            recorder: recorder,
            fallbackBotPolicy: resolvedPolicy,
            replaySeed: seed);
        return session;
    }

    private static bool[] ResolveHumanSeats(SessionConfig config)
    {
        bool[] humanSeats = new bool[GameState.PlayerCount];
        if (config.HumanSeats is null)
        {
            if (config.HumanSeat is byte single && single < GameState.PlayerCount)
            {
                humanSeats[single] = true;
            }

            return humanSeats;
        }

        foreach (byte seat in config.HumanSeats)
        {
            if (seat < GameState.PlayerCount)
            {
                humanSeats[seat] = true;
            }
        }

        return humanSeats;
    }
}
