using Mahjong.Core.Bot;
using Mahjong.Core.Content;
using Mahjong.Core.Content.Tables;
using Mahjong.Core.Rules;
using Mahjong.Session.Sync;

namespace Mahjong.Session;

/// <summary>
/// 同构会话的组装根：将内容目录、查表、随机种子、六流中枢与四座 <see cref="IPlayerProxy"/>
/// 装配成未启动的 <see cref="GameSession"/>（权威或镜像）。
/// </summary>
public static class LocalSessionFactory
{
    /// <summary>
    /// 按显式配置创建权威会话（<see cref="CreateAuthority"/> 的简写入口）；不调用 <see cref="GameSession.Start"/>。
    /// </summary>
    public static GameSession Create(
        SessionConfig config,
        ContentCatalog content,
        TableCatalog tables,
        ulong seed,
        IReadOnlyList<IPlayerProxy>? proxies = null,
        IPresentationSink? presentation = null,
        string replayId = "",
        IDecisionTraceRecorder? traceRecorder = null,
        ISyncRecorder? recorder = null,
        IBotPolicy? botPolicy = null) =>
        CreateAuthority(config, content, tables, seed, proxies, presentation, replayId, traceRecorder, recorder, botPolicy);

    /// <summary>
    /// 创建同构权威会话；不调用 <see cref="GameSession.Start"/>。
    /// 若未提供 <paramref name="proxies"/>，按 <paramref name="config"/> 自动为真人座装配
    /// <see cref="LocalUiPlayerProxy"/>、为 Bot 座装配 <see cref="BotPlayerProxy"/>。
    /// </summary>
    public static GameSession CreateAuthority(
        SessionConfig config,
        ContentCatalog content,
        TableCatalog tables,
        ulong seed,
        IReadOnlyList<IPlayerProxy>? proxies = null,
        IPresentationSink? presentation = null,
        string replayId = "",
        IDecisionTraceRecorder? traceRecorder = null,
        ISyncRecorder? recorder = null,
        IBotPolicy? botPolicy = null)
    {
        ArgumentNullException.ThrowIfNull(config);
        ArgumentNullException.ThrowIfNull(content);
        ArgumentNullException.ThrowIfNull(tables);

        var wins = new WinChecker(tables);
        TileType joker = ResolveJoker(content);
        var verifier = new CardAndSkillVerifier(wins, joker);
        IBotPolicy resolvedPolicy = botPolicy ?? new TableBotPolicy(tables, wins, verifier, joker);
        var rng = new Pcg32(seed);
        var hub = new SyncStreamHub();
        var channel = new AuthoritySyncChannel(hub);

        GameSession? session = null;
        IReadOnlyList<IPlayerProxy> resolvedProxies = proxies
            ?? BuildDefaultProxies(config, wins, joker, resolvedPolicy, () => session is null ? 0 : session.CurrentStepTick);

        session = new GameSession(
            config,
            content,
            wins,
            rng,
            channel,
            resolvedProxies,
            presentation,
            hub,
            replayId,
            traceRecorder,
            recorder,
            resolvedPolicy);
        return session;
    }

    /// <summary>
    /// 创建同构镜像会话（不持有随机源，不启动）：按 <paramref name="channel"/> 视角装配四座代理
    /// （座位视角为本座装配 <see cref="LocalUiPlayerProxy"/>、他座装配 <see cref="SpectatorNullProxy"/>；
    /// 观战与全景视角四座全为 <see cref="SpectatorNullProxy"/>）。
    /// </summary>
    public static GameSession CreateMirror(
        SessionConfig config,
        ContentCatalog content,
        TableCatalog tables,
        IMirrorSyncChannel channel,
        IReadOnlyList<IPlayerProxy>? proxies = null,
        IPresentationSink? presentation = null,
        string replayId = "",
        IDecisionTraceRecorder? traceRecorder = null)
    {
        ArgumentNullException.ThrowIfNull(config);
        ArgumentNullException.ThrowIfNull(content);
        ArgumentNullException.ThrowIfNull(tables);
        ArgumentNullException.ThrowIfNull(channel);

        var wins = new WinChecker(tables);
        IReadOnlyList<IPlayerProxy> resolvedProxies = proxies
            ?? BuildMirrorProxies(channel.Viewer, content, wins);

        return new GameSession(
            config,
            content,
            wins,
            rng: null,
            channel,
            resolvedProxies,
            presentation,
            streamHub: null,
            replayId,
            traceRecorder);
    }

    /// <summary>创建单人同构权威会话（0 座真人，1–3 座 Bot）；不启动。</summary>
    public static GameSession CreateSinglePlayer(
        ContentCatalog content,
        TableCatalog tables,
        ulong seed,
        int tickRate = 10,
        IPlayerProxy? humanProxy = null,
        IPresentationSink? presentation = null,
        string replayId = "",
        IDecisionTraceRecorder? traceRecorder = null,
        ISyncRecorder? recorder = null,
        int roundContinueTimeoutTicks = 0,
        IBotPolicy? botPolicy = null)
    {
        ArgumentNullException.ThrowIfNull(content);
        ArgumentNullException.ThrowIfNull(tables);

        SessionConfig config = new(
            HumanSeat: 0,
            BotCount: 3,
            TickRate: tickRate,
            RoundContinueTimeoutTicks: roundContinueTimeoutTicks);
        if (humanProxy is null)
        {
            return CreateAuthority(config, content, tables, seed, proxies: null, presentation, replayId, traceRecorder, recorder, botPolicy);
        }

        if (humanProxy.Seat != 0)
        {
            throw new ArgumentException("单人模式的真人代理必须绑定 0 号座位。", nameof(humanProxy));
        }

        var wins = new WinChecker(tables);
        TileType joker = ResolveJoker(content);
        var verifier = new CardAndSkillVerifier(wins, joker);
        IBotPolicy resolvedPolicy = botPolicy ?? new TableBotPolicy(tables, wins, verifier, joker);
        Func<PlayerState, Tile, bool> robbingKongPredicate = LocalUiPlayerProxy.CreateRobbingKongPredicate(wins, joker);
        var rng = new Pcg32(seed);
        var hub = new SyncStreamHub();
        var channel = new AuthoritySyncChannel(hub);

        GameSession? session = null;
        Func<long> tickProvider = () => session is null ? 0 : session.CurrentStepTick;
        IPlayerProxy[] proxies =
        [
            humanProxy,
            new BotPlayerProxy(1, resolvedPolicy, tickRate, tickProvider, robbingKongPredicate),
            new BotPlayerProxy(2, resolvedPolicy, tickRate, tickProvider, robbingKongPredicate),
            new BotPlayerProxy(3, resolvedPolicy, tickRate, tickProvider, robbingKongPredicate),
        ];

        session = new GameSession(
            config,
            content,
            wins,
            rng,
            channel,
            proxies,
            presentation,
            hub,
            replayId,
            traceRecorder,
            recorder,
            resolvedPolicy);
        return session;
    }

    /// <summary>创建四 Bot 同构权威会话；不启动。</summary>
    public static GameSession CreateFourBots(
        ContentCatalog content,
        TableCatalog tables,
        ulong seed,
        int tickRate = 10,
        IPresentationSink? presentation = null,
        string replayId = "",
        IDecisionTraceRecorder? traceRecorder = null,
        ISyncRecorder? recorder = null,
        IBotPolicy? botPolicy = null) =>
        CreateAuthority(
            new SessionConfig(HumanSeat: null, BotCount: 4, TickRate: tickRate),
            content,
            tables,
            seed,
            proxies: null,
            presentation,
            replayId,
            traceRecorder,
            recorder,
            botPolicy);

    private static IPlayerProxy[] BuildMirrorProxies(
        SyncStreamViewer viewer,
        ContentCatalog content,
        IWinChecker wins)
    {
        TileType joker = ResolveJoker(content);
        IPlayerProxy[] proxies = new IPlayerProxy[GameState.PlayerCount];
        for (byte seat = 0; seat < GameState.PlayerCount; seat++)
        {
            proxies[seat] = viewer.Kind == SyncStreamViewerKind.Seat && viewer.Seat == seat
                ? new LocalUiPlayerProxy(seat, wins, joker)
                : new SpectatorNullProxy(seat);
        }

        return proxies;
    }

    private static IPlayerProxy[] BuildDefaultProxies(
        SessionConfig config,
        IWinChecker wins,
        TileType joker,
        IBotPolicy botPolicy,
        Func<long> tickProvider)
    {
        bool[] humanSeats = ResolveHumanSeats(config);
        Func<PlayerState, Tile, bool> robbingKongPredicate = LocalUiPlayerProxy.CreateRobbingKongPredicate(wins, joker);
        IPlayerProxy[] proxies = new IPlayerProxy[GameState.PlayerCount];
        for (byte seat = 0; seat < GameState.PlayerCount; seat++)
        {
            proxies[seat] = humanSeats[seat]
                ? new LocalUiPlayerProxy(seat, wins, joker)
                : new BotPlayerProxy(seat, botPolicy, config.TickRate, tickProvider, robbingKongPredicate);
        }

        return proxies;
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

    private static TileType ResolveJoker(ContentCatalog content) =>
        content.Joker.Mode == JokerMode.FixedType && content.Joker.Type.HasValue
            ? content.Joker.Type.GetValueOrDefault()
            : default;
}
