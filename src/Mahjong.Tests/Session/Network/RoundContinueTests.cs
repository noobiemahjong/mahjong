using Mahjong.Core.Content;
using Mahjong.Core.Content.Tables;
using Mahjong.Core.Flow;
using Mahjong.Core.Protocol;
using Mahjong.Core.Rules;
using Mahjong.Session;
using Mahjong.Session.Network;
using Mahjong.Session.Sync;
using Mahjong.Tests.Session.Reconnect;
using Mahjong.Tests.Session.Support;
using Mahjong.Tests.Support;
using Xunit;

namespace Mahjong.Tests.Session.Network;

[Collection("network-loopback")]
public sealed class RoundContinueTests
{
    private const ulong TestSeed = 20261219UL;
    private static readonly Lazy<TableCatalog> TablesHolder =
        new(() => TableCatalog.Load(Path.Combine(RepoPaths.ContentDirectory, "tables")));

    private readonly TableCatalog _tables = TablesHolder.Value;

    [Fact]
    public void RoundContinueDisabledByDefault_KeepsSameTickNextRound()
    {
        var trace = new RecordingTrace();
        var config = new SessionConfig(HumanSeat: null, BotCount: 4, TickRate: 10);
        Assert.Equal(0, config.RoundContinueTimeoutTicks);

        GameSession session = LocalSessionFactory.CreateAuthority(
            config,
            SessionTestSupport.Content,
            _tables,
            TestSeed,
            traceRecorder: trace);
        session.Start();

        RunToGameOver(session);

        Assert.Equal(RoundController.TotalRounds, session.RoundResults.Count);
        Assert.DoesNotContain(trace.Entries, entry => entry.Kind == DecisionKind.RoundContinue);
    }

    [Fact]
    public void SinglePlayerInfiniteWait_PausesBeforeNextDealUntilPass()
    {
        var wins = new WinChecker(_tables);
        var verifier = SessionTestSupport.CreateVerifier(_tables);
        var content = SessionTestSupport.Content;
        TileType joker = SessionTestSupport.Joker;
        var trace = new RecordingTrace();
        var humanProxy = new LocalUiPlayerProxy(0, wins, joker);
        var sink = new RoundTrackingSink();

        GameSession session = LocalSessionFactory.CreateSinglePlayer(
            content,
            _tables,
            TestSeed,
            tickRate: 10,
            humanProxy: humanProxy,
            presentation: sink,
            traceRecorder: trace,
            roundContinueTimeoutTicks: -1);
        session.Start();

        long tick = 0;
        while (sink.RoundsEnded < 1 && tick < 20_000)
        {
            if (humanProxy.IsPromptOpen && humanProxy.ActiveDecision is { Kind: not DecisionKind.RoundContinue } active)
            {
                SubmitFirstLegalMove(humanProxy, active, session.State, verifier);
            }

            session.Step(++tick);
        }

        Assert.Equal(1, sink.RoundsEnded);
        Assert.Equal(1, sink.RoundsStarted);
        Assert.Equal(1, session.State.RoundNo);
        Assert.True(humanProxy.IsPromptOpen);
        Assert.Equal(DecisionKind.RoundContinue, humanProxy.ActiveDecision?.Kind);

        for (int extra = 0; extra < 50; extra++)
        {
            session.Step(++tick);
        }

        Assert.Equal(1, sink.RoundsStarted);
        Assert.Equal(1, session.State.RoundNo);

        Assert.True(humanProxy.SubmitFromUi(humanProxy.ActiveDecision!.Value.DecisionId, CommandVerb.Pass));
        session.Step(++tick);

        Assert.Equal(2, sink.RoundsStarted);
        Assert.Equal(2, session.State.RoundNo);
        Assert.Contains(trace.Entries, entry => entry.Kind == DecisionKind.RoundContinue);
    }

    [Fact]
    public void AllHumansConfirmContinue_StartsNextRoundImmediately()
    {
        var wins = new WinChecker(_tables);
        var verifier = SessionTestSupport.CreateVerifier(_tables);
        TileType joker = SessionTestSupport.Joker;
        var sink = new RoundTrackingSink();
        var humans = new HashSet<byte> { 0, 1 };
        var config = new SessionConfig(
            HumanSeat: null,
            BotCount: 2,
            TickRate: 10,
            HumanSeats: humans,
            RoundContinueTimeoutTicks: 150);

        GameSession? session = null;
        var proxy0 = new LocalUiPlayerProxy(0, wins, joker);
        var proxy1 = new LocalUiPlayerProxy(1, wins, joker);
        Func<long> tickProvider = () => session is null ? 0 : session.Tick;
        IPlayerProxy[] proxies =
        [
            proxy0,
            proxy1,
            new BotPlayerProxy(2, wins, verifier, 10, tickProvider, joker),
            new BotPlayerProxy(3, wins, verifier, 10, tickProvider, joker),
        ];

        session = LocalSessionFactory.CreateAuthority(
            config,
            SessionTestSupport.Content,
            _tables,
            TestSeed,
            proxies: proxies,
            presentation: sink);
        session.Start();

        long tick = 0;
        while (sink.RoundsEnded < 1 && tick < 20_000)
        {
            AutoPlayIfNeeded(proxy0, session.State, verifier);
            AutoPlayIfNeeded(proxy1, session.State, verifier);
            session.Step(++tick);
        }

        Assert.Equal(1, sink.RoundsEnded);
        Assert.Equal(1, sink.RoundsStarted);
        Assert.Equal(DecisionKind.RoundContinue, proxy0.ActiveDecision?.Kind);
        Assert.Equal(DecisionKind.RoundContinue, proxy1.ActiveDecision?.Kind);

        Assert.True(proxy0.SubmitFromUi(proxy0.ActiveDecision!.Value.DecisionId, CommandVerb.Pass));
        session.Step(++tick);
        Assert.Equal(1, sink.RoundsStarted);

        Assert.True(proxy1.SubmitFromUi(proxy1.ActiveDecision!.Value.DecisionId, CommandVerb.Pass));
        session.Step(++tick);
        Assert.Equal(2, sink.RoundsStarted);
    }

    [Fact]
    public void RoundContinueStateChanged_TracksPendingReadyTakeoverAndClearsOnAdvance()
    {
        var wins = new WinChecker(_tables);
        var verifier = SessionTestSupport.CreateVerifier(_tables);
        TileType joker = SessionTestSupport.Joker;
        var sink = new RoundTrackingSink();
        var humans = new HashSet<byte> { 0, 1, 2 };
        var config = new SessionConfig(
            HumanSeat: null,
            BotCount: 1,
            TickRate: 10,
            HumanSeats: humans,
            RoundContinueTimeoutTicks: 150);

        GameSession? session = null;
        var proxy0 = new LocalUiPlayerProxy(0, wins, joker);
        var proxy1 = new LocalUiPlayerProxy(1, wins, joker);
        var proxy2 = new LocalUiPlayerProxy(2, wins, joker);
        Func<long> tickProvider = () => session is null ? 0 : session.Tick;
        IPlayerProxy[] proxies =
        [
            proxy0,
            proxy1,
            proxy2,
            new BotPlayerProxy(3, wins, verifier, 10, tickProvider, joker),
        ];

        var transitions = new List<(byte PendingMask, byte ReadyMask)>();
        session = LocalSessionFactory.CreateAuthority(
            config,
            SessionTestSupport.Content,
            _tables,
            TestSeed,
            proxies: proxies,
            presentation: sink);
        session.RoundContinueStateChanged += (pending, ready) => transitions.Add((pending, ready));
        session.Start();

        long tick = 0;
        while (sink.RoundsEnded < 1 && tick < 20_000)
        {
            AutoPlayIfNeeded(proxy0, session.State, verifier);
            AutoPlayIfNeeded(proxy1, session.State, verifier);
            AutoPlayIfNeeded(proxy2, session.State, verifier);
            session.Step(++tick);
        }

        Assert.Equal(1, sink.RoundsEnded);
        Assert.Equal(((byte)0b0111, (byte)0b0000), session.CurrentRoundContinueState);
        Assert.Equal(((byte)0b0111, (byte)0b0000), transitions[0]);

        // 座位 0 提交 Pass：pending 移除 0，ready 置入 0。
        Assert.True(proxy0.SubmitFromUi(proxy0.ActiveDecision!.Value.DecisionId, CommandVerb.Pass));
        session.Step(++tick);
        Assert.Equal(((byte)0b0110, (byte)0b0001), session.CurrentRoundContinueState);

        // 座位 2 中途转托管：pending 移除 2，且不置入 ready。
        session.SetSeatOffline(2, (int)tick);
        session.TakeoverByBot(2);
        session.Step(++tick);
        Assert.Equal(((byte)0b0010, (byte)0b0001), session.CurrentRoundContinueState);

        // 座位 1 提交 Pass：全部就绪推进下一局并清零 (0, 0)。
        Assert.True(proxy1.SubmitFromUi(proxy1.ActiveDecision!.Value.DecisionId, CommandVerb.Pass));
        session.Step(++tick);
        Assert.Equal(2, sink.RoundsStarted);
        Assert.Equal(((byte)0, (byte)0), session.CurrentRoundContinueState);
        Assert.Equal(((byte)0, (byte)0), transitions[^1]);
    }

    [Fact]
    public async Task HostBroadcastsRoundContinueStateToPlayersAndSpectator_AndResendsOnMidJoin()
    {
        SessionConfig template = new(
            HumanSeat: null,
            BotCount: 4,
            TickRate: 255,
            TurnTimeoutTicks: 1,
            ResponseTimeoutTicks: 1,
            GraceTicks: 300,
            RoundContinueTimeoutTicks: -1);
        TcpSessionHostOptions options = new(
            "",
            "",
            template,
            SessionTestSupport.Content,
            _tables);
        await using TcpSessionHost host = NetworkTestKit.CreateHost(options, factory: new FastRoundContinueFactory());
        await using LoopbackClient hostClient = new(host);
        await using LoopbackClient guestClient = new(host);
        await using LoopbackClient spectatorClient = new(host);

        await hostClient.SendAsync(NetworkTestKit.BuildHello(SessionTestSupport.Content, name: "房主", avatarId: 1));
        _ = await hostClient.ReadWelcomeAsync();
        await guestClient.SendAsync(NetworkTestKit.BuildHello(SessionTestSupport.Content, name: "嘉宾", avatarId: 2));
        _ = await guestClient.ReadWelcomeAsync();
        await spectatorClient.SendAsync(NetworkTestKit.BuildHello(SessionTestSupport.Content, role: HandshakeRoles.Spectator, name: "观战", avatarId: 3));
        _ = await spectatorClient.ReadWelcomeAsync();

        await hostClient.SendAsync(ResumeReplayTests.BuildCommand(0, 1, LobbyVerbs.Start));
        await NetworkTestKit.WaitUntilAsync(() => host.Lobby.IsPlaying, "等待对局开始。");
        await NetworkTestKit.WaitUntilAsync(
            () => host.ActiveSession is { CurrentRoundContinueState: (0b0011, 0b0000) },
            "等待进入第 1 局局间结算等待态。");

        static async Task<RoundContinueStatePayload> WaitForRoundContinueAsync(
            LoopbackClient client,
            byte expectedPending,
            byte expectedReady)
        {
            using CancellationTokenSource timeout = new(NetworkTestKit.FrameTimeout);
            while (true)
            {
                (byte Type, byte[] Payload)? frame = await client.ReadFrameAsync(timeout.Token);
                Assert.NotNull(frame);
                if (frame.Value.Type == FrameTypes.Sync
                    && frame.Value.Payload.Length == SyncEncoder.KindBytes + RoundContinueStatePayload.PayloadBytes
                    && frame.Value.Payload[0] == SyncKinds.RoundContinue
                    && RoundContinueStatePayload.TryRead(frame.Value.Payload.AsSpan(1), out RoundContinueStatePayload state)
                    && state.PendingMask == expectedPending
                    && state.ReadyMask == expectedReady)
                {
                    return state;
                }
            }
        }

        // 两位玩家与观战都应收到 (0b0011, 0b0000)。
        Assert.Equal(new RoundContinueStatePayload(0b0011, 0b0000), await WaitForRoundContinueAsync(hostClient, 0b0011, 0b0000));
        Assert.Equal(new RoundContinueStatePayload(0b0011, 0b0000), await WaitForRoundContinueAsync(guestClient, 0b0011, 0b0000));
        Assert.Equal(new RoundContinueStatePayload(0b0011, 0b0000), await WaitForRoundContinueAsync(spectatorClient, 0b0011, 0b0000));

        // 座位 0 提交 Pass：全体收到 (0b0010, 0b0001)。
        long decisionId = host.ActiveSession!.ActiveDecision!.Value.DecisionId;
        await hostClient.SendAsync(ResumeReplayTests.BuildCommand(decisionId, 2, (byte)CommandVerb.Pass));
        Assert.Equal(new RoundContinueStatePayload(0b0010, 0b0001), await WaitForRoundContinueAsync(hostClient, 0b0010, 0b0001));
        Assert.Equal(new RoundContinueStatePayload(0b0010, 0b0001), await WaitForRoundContinueAsync(guestClient, 0b0010, 0b0001));
        Assert.Equal(new RoundContinueStatePayload(0b0010, 0b0001), await WaitForRoundContinueAsync(spectatorClient, 0b0010, 0b0001));

        // 局间等待期间新观战中途加入：应补发当前 (0b0010, 0b0001)。
        await using LoopbackClient lateSpectator = new(host);
        await lateSpectator.SendAsync(NetworkTestKit.BuildHello(SessionTestSupport.Content, role: HandshakeRoles.Spectator, name: "后入观战", avatarId: 4));
        _ = await lateSpectator.ReadWelcomeAsync();
        Assert.Equal(new RoundContinueStatePayload(0b0010, 0b0001), await WaitForRoundContinueAsync(lateSpectator, 0b0010, 0b0001));

        // 座位 1 提交 Pass：进入第 2 局，全体收到 (0, 0)。
        await guestClient.SendAsync(ResumeReplayTests.BuildCommand(decisionId, 1, (byte)CommandVerb.Pass));
        Assert.Equal(new RoundContinueStatePayload(0, 0), await WaitForRoundContinueAsync(hostClient, 0, 0));
        Assert.Equal(new RoundContinueStatePayload(0, 0), await WaitForRoundContinueAsync(guestClient, 0, 0));
        Assert.Equal(new RoundContinueStatePayload(0, 0), await WaitForRoundContinueAsync(spectatorClient, 0, 0));
        Assert.Equal(new RoundContinueStatePayload(0, 0), await WaitForRoundContinueAsync(lateSpectator, 0, 0));
    }

    private sealed class FastRoundContinueFactory : ISessionHostFactory
    {
        public GameSession Create(
            SessionConfig config,
            ContentCatalog content,
            TableCatalog tables,
            ulong seed,
            ISyncRecorder? recorder,
            string replayId) =>
            NetworkSessionFactory.Create(config with { TickRate = 1 }, content, tables, seed, recorder, replayId);
    }

    [Fact]
    public void RoundContinueTimeout_AutoAdvancesNextRound()
    {
        var wins = new WinChecker(_tables);
        var verifier = SessionTestSupport.CreateVerifier(_tables);
        TileType joker = SessionTestSupport.Joker;
        var sink = new RoundTrackingSink();
        var humanProxy = new LocalUiPlayerProxy(0, wins, joker);
        var config = new SessionConfig(
            HumanSeat: 0,
            BotCount: 3,
            TickRate: 10,
            RoundContinueTimeoutTicks: 20);

        GameSession? session = null;
        Func<long> tickProvider = () => session is null ? 0 : session.Tick;
        IPlayerProxy[] proxies =
        [
            humanProxy,
            new BotPlayerProxy(1, wins, verifier, 10, tickProvider, joker),
            new BotPlayerProxy(2, wins, verifier, 10, tickProvider, joker),
            new BotPlayerProxy(3, wins, verifier, 10, tickProvider, joker),
        ];

        session = LocalSessionFactory.CreateAuthority(
            config,
            SessionTestSupport.Content,
            _tables,
            TestSeed,
            proxies: proxies,
            presentation: sink);
        session.Start();

        long tick = 0;
        while (sink.RoundsEnded < 1 && tick < 20_000)
        {
            AutoPlayIfNeeded(humanProxy, session.State, verifier);
            session.Step(++tick);
        }

        Assert.Equal(1, sink.RoundsEnded);
        Assert.Equal(DecisionKind.RoundContinue, humanProxy.ActiveDecision?.Kind);
        long endTick = tick;

        while (sink.RoundsStarted < 2 && tick < endTick + 40)
        {
            session.Step(++tick);
        }

        Assert.Equal(2, sink.RoundsStarted);
        Assert.True(tick - endTick >= 19);
    }

    [Fact]
    public void EighthRoundEnded_SkipsRoundContinueAndEmitsGameEnded()
    {
        var wins = new WinChecker(_tables);
        var verifier = SessionTestSupport.CreateVerifier(_tables);
        TileType joker = SessionTestSupport.Joker;
        var sink = new RoundTrackingSink();
        var trace = new RecordingTrace();
        var humanProxy = new LocalUiPlayerProxy(0, wins, joker);
        var config = new SessionConfig(
            HumanSeat: 0,
            BotCount: 3,
            TickRate: 10,
            RoundContinueTimeoutTicks: -1);

        GameSession? session = null;
        Func<long> tickProvider = () => session is null ? 0 : session.Tick;
        IPlayerProxy[] proxies =
        [
            humanProxy,
            new BotPlayerProxy(1, wins, verifier, 10, tickProvider, joker),
            new BotPlayerProxy(2, wins, verifier, 10, tickProvider, joker),
            new BotPlayerProxy(3, wins, verifier, 10, tickProvider, joker),
        ];

        session = LocalSessionFactory.CreateAuthority(
            config,
            SessionTestSupport.Content,
            _tables,
            TestSeed,
            proxies: proxies,
            presentation: sink,
            traceRecorder: trace);
        session.Start();

        long tick = 0;
        while (!session.IsGameOver && tick < 100_000)
        {
            if (humanProxy.IsPromptOpen && humanProxy.ActiveDecision is DecisionContext active)
            {
                if (active.Kind == DecisionKind.RoundContinue)
                {
                    humanProxy.SubmitFromUi(active.DecisionId, CommandVerb.Pass);
                }
                else
                {
                    SubmitFirstLegalMove(humanProxy, active, session.State, verifier);
                }
            }

            session.Step(++tick);
        }

        Assert.True(session.IsGameOver);
        Assert.True(sink.GameEnded);
        Assert.Equal(RoundController.TotalRounds, sink.RoundsEnded);
        Assert.Equal(RoundController.TotalRounds - 1, trace.Entries.Count(entry => entry.Kind == DecisionKind.RoundContinue));
    }

    private static void RunToGameOver(GameSession session)
    {
        long tick = 0;
        while (!session.IsGameOver && tick < 100_000)
        {
            session.Step(++tick);
        }

        Assert.True(session.IsGameOver);
    }

    private static void AutoPlayIfNeeded(LocalUiPlayerProxy proxy, GameState state, CardAndSkillVerifier verifier)
    {
        if (proxy.IsPromptOpen && proxy.ActiveDecision is { Kind: not DecisionKind.RoundContinue } active)
        {
            SubmitFirstLegalMove(proxy, active, state, verifier);
        }
    }

    private static void SubmitFirstLegalMove(
        LocalUiPlayerProxy proxy,
        DecisionContext active,
        GameState state,
        CardAndSkillVerifier verifier)
    {
        AllowedVerbs verbs = proxy.AvailableVerbs;
        if ((verbs & AllowedVerbs.Win) != 0)
        {
            proxy.SubmitFromUi(active.DecisionId, CommandVerb.Win);
            return;
        }

        if ((verbs & AllowedVerbs.Discard) != 0)
        {
            PlayerState player = state.Players[proxy.Seat];
            for (int slot = 0; slot < player.Hand.Count; slot++)
            {
                if (verifier.Verify(state, player, null, player.Hand[slot], null))
                {
                    proxy.SubmitFromUi(active.DecisionId, CommandVerb.Discard, slot, player.Hand[slot].Id);
                    return;
                }
            }
        }

        if ((verbs & AllowedVerbs.Pass) != 0)
        {
            proxy.SubmitFromUi(active.DecisionId, CommandVerb.Pass);
        }
    }

    private sealed class RecordingTrace : IDecisionTraceRecorder
    {
        public List<DecisionTraceEntry> Entries { get; } = [];

        public void Record(in DecisionTraceEntry entry) => Entries.Add(entry);
    }

    private sealed class RoundTrackingSink : IPresentationSink
    {
        public int RoundsStarted { get; private set; }

        public int RoundsEnded { get; private set; }

        public bool GameEnded { get; private set; }

        public void OnRoundStarted(byte roundNo, byte bankerSeat, ushort wallCount, byte dealerStreak) => RoundsStarted++;

        public void OnDealt(byte seat, IReadOnlyList<Tile> tiles)
        {
        }

        public void OnTurnStarted(byte seat, long deadlineTick)
        {
        }

        public void OnDrew(byte seat, Tile tile, ushort wallCount)
        {
        }

        public void OnDiscarded(byte seat, int slot, Tile tile)
        {
        }

        public void OnMeld(byte seat, MeldKind kind, IReadOnlyList<Tile> tiles, byte targetSeat)
        {
        }

        public void OnHorseRevealed(byte horseSeat, Tile tile)
        {
        }

        public void OnTilesRevealed(byte seat, IReadOnlyList<Tile> tiles)
        {
        }

        public void OnRoundEnded(RoundResult result) => RoundsEnded++;

        public void OnGameEnded(IReadOnlyList<short> totalScores, IReadOnlyList<byte> ranking, string replayId) => GameEnded = true;

        public void OnSeatStateChanged(byte seat, SeatState state)
        {
        }
    }
}
