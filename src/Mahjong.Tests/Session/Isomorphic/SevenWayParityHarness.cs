using Mahjong.Core.Content;
using Mahjong.Core.Content.Tables;
using Mahjong.Core.Flow;
using Mahjong.Core.Rules;
using Mahjong.Session;
using Mahjong.Session.Sync;
using Xunit;

namespace Mahjong.Tests.Session.Isomorphic;

/// <summary>
/// 测试用决策轨迹记录器：记录每个决策点完成同步后的 <see cref="DecisionTraceEntry"/> 列表，
/// 供七端内存对拍逐条比对轨迹一致性。
/// </summary>
public sealed class RecordingDecisionTrace : IDecisionTraceRecorder
{
    public List<DecisionTraceEntry> Entries { get; } = [];

    public void Record(in DecisionTraceEntry entry) => Entries.Add(entry);
}

/// <summary>
/// 记录全部 11 种表现回调计数与事件明细的测试接收器，用于验证追帧静默期零回调与恢复后正常触发。
/// </summary>
public sealed class CountingPresentationSink : IPresentationSink
{
    public int TotalCallbacks { get; private set; }

    public int RoundStartedCount { get; private set; }

    public int DealtCount { get; private set; }

    public int TurnStartedCount { get; private set; }

    public int DrewCount { get; private set; }

    public int DiscardedCount { get; private set; }

    public int MeldCount { get; private set; }

    public int HorseRevealedCount { get; private set; }

    public int TilesRevealedCount { get; private set; }

    public int RoundEndedCount { get; private set; }

    public int GameEndedCount { get; private set; }

    public int SeatStateChangedCount { get; private set; }

    public List<(byte Seat, SeatState State)> SeatStates { get; } = [];

    public void ResetCounts()
    {
        TotalCallbacks = 0;
        RoundStartedCount = 0;
        DealtCount = 0;
        TurnStartedCount = 0;
        DrewCount = 0;
        DiscardedCount = 0;
        MeldCount = 0;
        HorseRevealedCount = 0;
        TilesRevealedCount = 0;
        RoundEndedCount = 0;
        GameEndedCount = 0;
        SeatStateChangedCount = 0;
        SeatStates.Clear();
    }

    public void OnRoundStarted(byte roundNo, byte bankerSeat, ushort wallCount, byte dealerStreak)
    {
        TotalCallbacks++;
        RoundStartedCount++;
    }

    public void OnDealt(byte seat, IReadOnlyList<Tile> tiles)
    {
        TotalCallbacks++;
        DealtCount++;
    }

    public void OnTurnStarted(byte seat, long deadlineTick)
    {
        TotalCallbacks++;
        TurnStartedCount++;
    }

    public void OnDrew(byte seat, Tile tile, ushort wallCount)
    {
        TotalCallbacks++;
        DrewCount++;
    }

    public void OnDiscarded(byte seat, int slot, Tile tile)
    {
        TotalCallbacks++;
        DiscardedCount++;
    }

    public void OnMeld(byte seat, MeldKind kind, IReadOnlyList<Tile> tiles, byte targetSeat)
    {
        TotalCallbacks++;
        MeldCount++;
    }

    public void OnHorseRevealed(byte horseSeat, Tile tile)
    {
        TotalCallbacks++;
        HorseRevealedCount++;
    }

    public void OnTilesRevealed(byte seat, IReadOnlyList<Tile> tiles)
    {
        TotalCallbacks++;
        TilesRevealedCount++;
    }

    public void OnRoundEnded(RoundResult result)
    {
        TotalCallbacks++;
        RoundEndedCount++;
    }

    public void OnGameEnded(IReadOnlyList<short> totalScores, IReadOnlyList<byte> ranking, string replayId)
    {
        TotalCallbacks++;
        GameEndedCount++;
    }

    public void OnSeatStateChanged(byte seat, SeatState state)
    {
        TotalCallbacks++;
        SeatStateChangedCount++;
        SeatStates.Add((seat, state));
    }
}

/// <summary>
/// 无网络、纯内存七端对拍夹具（1 权威 + 4 座镜像 + 1 身份盲观战 + 1 全景镜像）：
/// 在每个决策点完成状态转移后执行公开视图哈希比对、七端轨迹比对，并在每次进入弃牌/抢杠响应点时
/// 断言「权威候选座位集 == 四座镜像各自本地 CardAndSkillVerifier 判定集」。
/// </summary>
public sealed class SevenWayParityHarness
{
    private readonly ContentCatalog _content;
    private readonly TableCatalog _tables;
    private readonly SessionConfig _config;
    private readonly WinChecker _wins;
    private readonly TileType _joker;
    private readonly Dictionary<long, byte> _mirrorResponsePromptMasks = [];
    private readonly HashSet<long> _checkedResponseDecisionIds = [];

    private long _authorityTick;
    private long _mirrorStepTick;
    private int _verifiedDecisionPoints;
    private int _verifiedResponsePoints;

    public SevenWayParityHarness(
        ContentCatalog content,
        TableCatalog tables,
        ulong seed,
        SessionConfig? config = null,
        IReadOnlyList<IPlayerProxy>? authorityProxies = null)
    {
        _content = content;
        _tables = tables;
        _config = config ?? new SessionConfig(HumanSeat: null, BotCount: 4, TickRate: 10);
        _wins = new WinChecker(tables);
        _joker = content.Joker.Mode == JokerMode.FixedType && content.Joker.Type.HasValue
            ? content.Joker.Type.GetValueOrDefault()
            : default;

        AuthorityTrace = new RecordingDecisionTrace();
        Authority = IsomorphicSessionFactory.CreateAuthority(
            _config,
            content,
            tables,
            seed,
            proxies: authorityProxies,
            traceRecorder: AuthorityTrace);

        SeatChannels = new MirrorSyncChannel[GameState.PlayerCount];
        SeatMirrors = new IsomorphicGameSession[GameState.PlayerCount];
        SeatTraces = new RecordingDecisionTrace[GameState.PlayerCount];
        SeatLocalProxies = new LocalUiPlayerProxy[GameState.PlayerCount];

        for (byte seat = 0; seat < GameState.PlayerCount; seat++)
        {
            SeatChannels[seat] = new MirrorSyncChannel(SyncStreamViewer.ForSeat(seat));
            SeatTraces[seat] = new RecordingDecisionTrace();
            SeatMirrors[seat] = IsomorphicSessionFactory.CreateMirror(
                _config,
                content,
                tables,
                SeatChannels[seat],
                traceRecorder: SeatTraces[seat]);
            SeatLocalProxies[seat] = (LocalUiPlayerProxy)SeatMirrors[seat].GetActiveProxy(seat);
            byte capturedSeat = seat;
            SeatLocalProxies[seat].PromptOpened += (ctx, _) =>
            {
                if (ctx.Kind is DecisionKind.DiscardResponse or DecisionKind.RobbingKongResponse)
                {
                    _mirrorResponsePromptMasks.TryGetValue(ctx.DecisionId, out byte mask);
                    _mirrorResponsePromptMasks[ctx.DecisionId] = (byte)(mask | (1 << capturedSeat));
                }
            };
        }

        SpectatorChannel = new MirrorSyncChannel(SyncStreamViewer.Spectator);
        SpectatorTrace = new RecordingDecisionTrace();
        SpectatorMirror = IsomorphicSessionFactory.CreateMirror(
            _config,
            content,
            tables,
            SpectatorChannel,
            traceRecorder: SpectatorTrace);

        PanoramaChannel = new MirrorSyncChannel(SyncStreamViewer.Panorama);
        PanoramaTrace = new RecordingDecisionTrace();
        PanoramaMirror = IsomorphicSessionFactory.CreateMirror(
            _config,
            content,
            tables,
            PanoramaChannel,
            traceRecorder: PanoramaTrace);
    }

    public IsomorphicGameSession Authority { get; }

    public RecordingDecisionTrace AuthorityTrace { get; }

    public MirrorSyncChannel[] SeatChannels { get; }

    public IsomorphicGameSession[] SeatMirrors { get; }

    public RecordingDecisionTrace[] SeatTraces { get; }

    public LocalUiPlayerProxy[] SeatLocalProxies { get; }

    public MirrorSyncChannel SpectatorChannel { get; }

    public IsomorphicGameSession SpectatorMirror { get; }

    public RecordingDecisionTrace SpectatorTrace { get; }

    public MirrorSyncChannel PanoramaChannel { get; }

    public IsomorphicGameSession PanoramaMirror { get; }

    public RecordingDecisionTrace PanoramaTrace { get; }

    public SyncStreamHub Hub => Authority.StreamHub!;

    public long AuthorityTick => _authorityTick;

    public int VerifiedDecisionPoints => _verifiedDecisionPoints;

    public int VerifiedResponsePoints => _verifiedResponsePoints;

    public void StartAll()
    {
        Authority.Start();
        for (byte seat = 0; seat < GameState.PlayerCount; seat++)
        {
            SeatMirrors[seat].Start();
        }

        SpectatorMirror.Start();
        PanoramaMirror.Start();
    }

    /// <summary>推进权威端 1 tick，同步拉取并推进全部 6 个镜像，在决策点闭环后执行全量对拍与候选集校验。</summary>
    public void StepAndVerify()
    {
        int traceCountBefore = AuthorityTrace.Entries.Count;
        Authority.Step(++_authorityTick);
        SyncAllMirrors();

        // 若当前停在活跃响应窗口，校验权威候选集 == 四座镜像本地校验器候选集 + LocalUiPlayerProxy 弹框集。
        if (Authority.ActiveDecision is DecisionContext active
            && active.Kind is DecisionKind.DiscardResponse or DecisionKind.RobbingKongResponse
            && _checkedResponseDecisionIds.Add(active.DecisionId))
        {
            AssertActiveResponseCandidateParity(active);
            _verifiedResponsePoints++;
        }

        // 若本拍有新决策完成（ActionAnswer 与配对 CardReveal 及状态转移均已在同拍完成），执行七端对拍。
        if (AuthorityTrace.Entries.Count > traceCountBefore)
        {
            // 对本拍所有 0 延迟隐式自动 Pass 的响应决策点，断言四座镜像本地校验器也均未弹出响应提示。
            for (int index = traceCountBefore; index < AuthorityTrace.Entries.Count; index++)
            {
                DecisionTraceEntry entry = AuthorityTrace.Entries[index];
                if (entry.Kind is DecisionKind.DiscardResponse or DecisionKind.RobbingKongResponse
                    && _checkedResponseDecisionIds.Add(entry.DecisionId))
                {
                    byte mirrorPromptMask = _mirrorResponsePromptMasks.GetValueOrDefault(entry.DecisionId);
                    Assert.Equal((byte)0, mirrorPromptMask);
                    _verifiedResponsePoints++;
                }
            }

            AssertSevenWayParity();
            _verifiedDecisionPoints++;
        }
    }

    /// <summary>推进至整场 8 局结束，并在终局执行全景 ComputePublicView(255) 逐字节一致性校验。</summary>
    public void RunToGameOver(int maxTicks = 200_000)
    {
        if (!Authority.IsStarted)
        {
            StartAll();
        }

        int steps = 0;
        while (!Authority.IsGameOver)
        {
            Assert.True(++steps <= maxTicks, $"七端对拍超过上限 {maxTicks} tick 仍未结束。");
            StepAndVerify();
        }

        AssertSevenWayParity();
        AssertFinalPanoramaParity();
    }

    /// <summary>拉取全部 6 条流的新记录并推进对应镜像直至队列排空。</summary>
    public void SyncAllMirrors()
    {
        for (byte seat = 0; seat < GameState.PlayerCount; seat++)
        {
            SyncSingleMirror(SeatMirrors[seat], SeatChannels[seat], Hub.ForSeat(seat));
        }

        SyncSingleMirror(SpectatorMirror, SpectatorChannel, Hub.ForSpectator());
        SyncSingleMirror(PanoramaMirror, PanoramaChannel, Hub.ForPanorama());
    }

    /// <summary>创建一个全新的重连/中途观战镜像（支持挂接 DetachablePresentationSink）并从 seq = 1 追帧到当前 LastSeq。</summary>
    public (IsomorphicGameSession Mirror, MirrorSyncChannel Channel, RecordingDecisionTrace Trace, DetachablePresentationSink DetachableSink, CountingPresentationSink InnerSink)
        CreateAndCatchUpMirror(SyncStreamViewer viewer, bool useSeatControlUiAttach = true)
    {
        var channel = new MirrorSyncChannel(viewer);
        var trace = new RecordingDecisionTrace();
        var innerSink = new CountingPresentationSink();
        var detachableSink = new DetachablePresentationSink(innerSink, initiallyDetached: !useSeatControlUiAttach);
        IsomorphicGameSession mirror = IsomorphicSessionFactory.CreateMirror(
            _config,
            _content,
            _tables,
            channel,
            presentation: detachableSink,
            traceRecorder: trace);
        mirror.Start();

        ISyncStream stream = viewer.Kind switch
        {
            SyncStreamViewerKind.Seat => Hub.ForSeat(viewer.Seat),
            SyncStreamViewerKind.Spectator => Hub.ForSpectator(),
            _ => Hub.ForPanorama(),
        };

        if (useSeatControlUiAttach)
        {
            channel.Enqueue(SyncRecord.FromSeatControl(SeatControlPayload.ForUiAttachMode(viewer.Seat, UiAttachMode.Detached)));
        }

        IReadOnlyList<SyncRecord> history = stream.GetRecordsFrom(1);
        long localStep = 0;
        const int chunkSize = 64;
        for (int offset = 0; offset < history.Count; offset += chunkSize)
        {
            int end = Math.Min(offset + chunkSize, history.Count);
            for (int index = offset; index < end; index++)
            {
                channel.Enqueue(history[index]);
            }

            int guard = 0;
            while (channel.PendingCount > 0 || channel.PendingSeatControlCount > 0)
            {
                Assert.True(++guard <= 200, "追帧单批未能在预期步数内排空。");
                mirror.Step(++localStep);
            }
        }

        // 追帧期间必须零表现回调。
        Assert.Equal(0, innerSink.TotalCallbacks);

        if (useSeatControlUiAttach)
        {
            channel.Enqueue(SyncRecord.FromSeatControl(SeatControlPayload.ForUiAttachMode(viewer.Seat, UiAttachMode.Attached)));
            mirror.Step(++localStep);
        }
        else
        {
            detachableSink.SetDetached(false);
        }

        Assert.False(detachableSink.IsDetached);
        return (mirror, channel, trace, detachableSink, innerSink);
    }

    public void AssertSevenWayParity()
    {
        for (byte seat = 0; seat < GameState.PlayerCount; seat++)
        {
            Assert.Equal(Authority.IsGameOver, SeatMirrors[seat].IsGameOver);
            Assert.Equal(Authority.CurrentDecisionId, SeatMirrors[seat].CurrentDecisionId);
            Assert.Equal(Authority.ActiveDecision?.DecisionId, SeatMirrors[seat].ActiveDecision?.DecisionId);
            Assert.Equal(
                StateHash.ComputePublicView(Authority.State, seat),
                StateHash.ComputePublicView(SeatMirrors[seat].State, seat));
            AssertTraceEqual(AuthorityTrace.Entries, SeatTraces[seat].Entries);
            AssertSeatStatesEqual(Authority, SeatMirrors[seat]);
        }

        Assert.Equal(Authority.IsGameOver, SpectatorMirror.IsGameOver);
        Assert.Equal(Authority.CurrentDecisionId, SpectatorMirror.CurrentDecisionId);
        Assert.Equal(Authority.ActiveDecision?.DecisionId, SpectatorMirror.ActiveDecision?.DecisionId);
        AssertSpectatorPublicStateEqual(Authority.State, SpectatorMirror.State);
        AssertTraceEqual(AuthorityTrace.Entries, SpectatorTrace.Entries);
        AssertSeatStatesEqual(Authority, SpectatorMirror);

        Assert.Equal(Authority.IsGameOver, PanoramaMirror.IsGameOver);
        Assert.Equal(Authority.CurrentDecisionId, PanoramaMirror.CurrentDecisionId);
        Assert.Equal(Authority.ActiveDecision?.DecisionId, PanoramaMirror.ActiveDecision?.DecisionId);
        Assert.Equal(
            StateHash.ComputePublicView(Authority.State, ZoneId.PublicSeat),
            StateHash.ComputePublicView(PanoramaMirror.State, ZoneId.PublicSeat));
        AssertTraceEqual(AuthorityTrace.Entries, PanoramaTrace.Entries);
        AssertSeatStatesEqual(Authority, PanoramaMirror);
    }

    public void AssertFinalPanoramaParity()
    {
        Assert.True(Authority.IsGameOver);
        Assert.True(PanoramaMirror.IsGameOver);
        Assert.Equal(8, Authority.RoundResults.Count);
        Assert.Equal(8, PanoramaMirror.RoundResults.Count);
        Assert.Equal(
            StateHash.ComputePublicView(Authority.State, ZoneId.PublicSeat),
            StateHash.ComputePublicView(PanoramaMirror.State, ZoneId.PublicSeat));
    }

    public static void AssertSpectatorPublicStateEqual(GameState authority, GameState spectator)
    {
        Assert.Equal(authority.RoundNo, spectator.RoundNo);
        Assert.Equal(authority.CurrentSeat, spectator.CurrentSeat);
        Assert.Equal(authority.Wall.Count, spectator.Wall.Count);
        Assert.Equal(authority.Revealed.Count, spectator.Revealed.Count);
        for (int index = 0; index < authority.Revealed.Count; index++)
        {
            Assert.Equal(authority.Revealed[index], spectator.Revealed[index]);
        }

        for (byte seat = 0; seat < GameState.PlayerCount; seat++)
        {
            PlayerState authPlayer = authority.Players[seat];
            PlayerState specPlayer = spectator.Players[seat];
            Assert.Equal(authPlayer.IsBanker, specPlayer.IsBanker);
            Assert.Equal(authPlayer.Score, specPlayer.Score);
            Assert.Equal(authPlayer.Hand.Count, specPlayer.Hand.Count);
            Assert.Equal(authPlayer.Melds.Count, specPlayer.Melds.Count);
            for (int meldIndex = 0; meldIndex < authPlayer.Melds.Count; meldIndex++)
            {
                Meld authMeld = authPlayer.Melds[meldIndex];
                Meld specMeld = specPlayer.Melds[meldIndex];
                Assert.Equal(authMeld.Kind, specMeld.Kind);
                Assert.Equal(authMeld.Opened, specMeld.Opened);
                Assert.Equal(authMeld.TargetSeat, specMeld.TargetSeat);
                Assert.Equal(authMeld.Tiles.Count, specMeld.Tiles.Count);
                for (int tileIndex = 0; tileIndex < authMeld.Tiles.Count; tileIndex++)
                {
                    Assert.Equal(authMeld.Tiles[tileIndex], specMeld.Tiles[tileIndex]);
                }
            }

            Assert.Equal(authPlayer.Discards.Count, specPlayer.Discards.Count);
            for (int discardIndex = 0; discardIndex < authPlayer.Discards.Count; discardIndex++)
            {
                Assert.Equal(authPlayer.Discards[discardIndex], specPlayer.Discards[discardIndex]);
            }
        }
    }

    public static void AssertTraceEqual(IReadOnlyList<DecisionTraceEntry> expected, IReadOnlyList<DecisionTraceEntry> actual)
    {
        Assert.Equal(expected.Count, actual.Count);
        for (int index = 0; index < expected.Count; index++)
        {
            Assert.Equal(expected[index], actual[index]);
        }
    }

    private static void AssertSeatStatesEqual(IsomorphicGameSession authority, IsomorphicGameSession mirror)
    {
        for (byte seat = 0; seat < GameState.PlayerCount; seat++)
        {
            Assert.Equal(authority.GetSeatState(seat), mirror.GetSeatState(seat));
        }
    }

    private void AssertActiveResponseCandidateParity(DecisionContext active)
    {
        Assert.True(active.TargetTile.HasValue);
        Tile target = active.TargetTile.Value;
        byte actorSeat = Authority.State.CurrentSeat;

        byte authorityMask = 0;
        byte mirrorVerifierMask = 0;
        byte mirrorPromptMask = 0;

        for (byte seat = 0; seat < GameState.PlayerCount; seat++)
        {
            if (seat == actorSeat)
            {
                continue;
            }

            bool authCanRespond = CanSeatRespond(Authority.State, Authority.Verifier, seat, active.Kind, target);
            if (authCanRespond)
            {
                authorityMask |= (byte)(1 << seat);
            }

            IsomorphicGameSession seatMirror = SeatMirrors[seat];
            Assert.Equal(active.DecisionId, seatMirror.ActiveDecision?.DecisionId);
            bool mirrorCanRespond = CanSeatRespond(seatMirror.State, seatMirror.Verifier, seat, active.Kind, target);
            if (mirrorCanRespond)
            {
                mirrorVerifierMask |= (byte)(1 << seat);
            }

            if (SeatLocalProxies[seat].IsPromptOpen)
            {
                mirrorPromptMask |= (byte)(1 << seat);
            }
        }

        Assert.Equal(authorityMask, mirrorVerifierMask);
        Assert.Equal(authorityMask, mirrorPromptMask);
    }

    private bool CanSeatRespond(
        GameState state,
        ICardAndSkillVerifier verifier,
        byte seat,
        DecisionKind kind,
        Tile target)
    {
        PlayerState player = state.Players[seat];
        if (kind == DecisionKind.DiscardResponse)
        {
            return verifier.Verify(state, player, SkillId.Pong, card: null, targetCard: target)
                || verifier.Verify(state, player, SkillId.Kong, card: null, targetCard: target);
        }

        if (kind == DecisionKind.RobbingKongResponse)
        {
            IReadOnlyList<Tile> hand = player.Hand.Items;
            Tile[] combined = new Tile[hand.Count + 1];
            for (int index = 0; index < hand.Count; index++)
            {
                combined[index] = hand[index];
            }

            combined[hand.Count] = target;
            return _wins.IsSevenPairs(combined, _joker) || _wins.IsWin(combined, player.Melds, _joker);
        }

        return false;
    }

    private void SyncSingleMirror(IsomorphicGameSession mirror, MirrorSyncChannel channel, ISyncStream stream)
    {
        channel.PullFrom(stream);
        int guard = 0;
        while (channel.PendingCount > 0 || channel.PendingSeatControlCount > 0)
        {
            Assert.True(++guard <= 100, $"镜像 {channel.Viewer} 在 100 步内未能排空待消费记录。");
            mirror.Step(++_mirrorStepTick);
        }
    }
}
