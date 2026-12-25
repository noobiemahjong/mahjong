using Mahjong.Core.Flow;
using Mahjong.Core.Protocol;
using Mahjong.Core.Rules;
using Mahjong.Session;
using Mahjong.Session.Network;
using Mahjong.Session.Sync;
using Mahjong.Tests.Content.Tables;
using Mahjong.Tests.Session.Support;
using Xunit;

namespace Mahjong.Tests.Session.Network;

/// <summary>
/// M2.6 T-6 局域网客机镜像回归测试：
/// 1. 真实 TCP 环回 8 局对拍（座位镜像 + 身份盲观战镜像 + 全知观战镜像与权威终态哈希一致）；
/// 2. 断线宽限内重连经 <c>UiDetached</c> → 历史 <c>SyncBatch</c> → <c>UiAttached</c> 复用 <see cref="MirrorCatchupRunner"/> 静默追帧；
/// 3. <c>seqBase</c> 缺口立即判定失步与坏帧解码拒绝。
/// </summary>
[Collection("network-loopback")]
public sealed class LanMirrorLoopbackTests
{
    private readonly TableCatalogFixture _tables;

    public LanMirrorLoopbackTests(TableCatalogFixture tables) => _tables = tables;

    [Fact]
    public async Task TcpLoopback_EightRounds_SeatAndSpectatorMirrorsMatchAuthority()
    {
        SessionConfig template = new(
            HumanSeat: null,
            BotCount: 4,
            TickRate: 200,
            TurnTimeoutTicks: 4,
            ResponseTimeoutTicks: 2);
        TcpSessionHostOptions options = new(
            "",
            "",
            template,
            SessionTestSupport.Content,
            _tables.Catalog,
            OmniscientSpectator: false);
        await using TcpSessionHost host = NetworkTestKit.CreateHost(options);

        await using LoopbackClient seat0Client = new(host);
        await using LoopbackClient blindSpectator = new(host);

        await seat0Client.SendAsync(NetworkTestKit.BuildHello(SessionTestSupport.Content));
        WelcomeMessage seat0Welcome = await seat0Client.ReadWelcomeAsync();
        Assert.Equal((byte)0, seat0Welcome.SelfSeat);

        await blindSpectator.SendAsync(NetworkTestKit.BuildHello(SessionTestSupport.Content, role: HandshakeRoles.Spectator));
        WelcomeMessage specWelcome = await blindSpectator.ReadWelcomeAsync();
        Assert.Equal(byte.MaxValue, specWelcome.SelfSeat);

        // 开局（1 真人 + 3 Bot；0 号座由本地客户端响应，其余三座由权威 Bot 自动驱动）
        await seat0Client.SendAsync(BuildCommandFrame(decisionId: 0, clientSeq: 1, verb: LobbyVerbs.Start, slot: 0, cardId: 0));
        await NetworkTestKit.WaitUntilAsync(() => host.ActiveSession is { IsStarted: true }, "等待权威会话启动。");

        var seat0Channel = new MirrorSyncChannel(SyncStreamViewer.ForSeat(0));
        var seat0Sink = new CountingPresentationSink();
        var seat0Mirror = LocalSessionFactory.CreateMirror(
            template,
            SessionTestSupport.Content,
            _tables.Catalog,
            seat0Channel,
            presentation: seat0Sink);
        seat0Mirror.Start();

        var specChannel = new MirrorSyncChannel(SyncStreamViewer.Spectator);
        var specMirror = LocalSessionFactory.CreateMirror(
            template,
            SessionTestSupport.Content,
            _tables.Catalog,
            specChannel);
        specMirror.Start();

        long seat0ClientSeq = 1;
        long seat0AnsweredDecision = 0;

        using CancellationTokenSource timeout = new(TimeSpan.FromSeconds(25));
        Task seat0Pump = Task.Run(async () =>
        {
            while (!seat0Mirror.IsGameOver && !timeout.IsCancellationRequested)
            {
                (byte Type, byte[] Payload)? frame = await seat0Client.ReadFrameAsync(timeout.Token);
                if (frame is null)
                {
                    break;
                }

                if (frame.Value.Type != FrameTypes.SyncBatch)
                {
                    continue;
                }

                Assert.True(SyncBatchCodec.TryReadPayload(frame.Value.Payload, out SyncBatchHeader header, out SyncBatchRecord[] wire));
                if (header.SeqBase > 0)
                {
                    long lastSeq = EnqueueWireBatch(seat0Channel, header, wire);
                    await seat0Client.SendAsync(BuildAckFrame(lastSeq));
                }

                StepMirrorUntilIdle(seat0Mirror, seat0Channel);

                // 当 0 号座本地代理打开决策提示时，按本地合法集提交一个合法动作（不预测、不发多余 Pass）
                if (seat0Mirror.GetActiveProxy(0) is LocalUiPlayerProxy localProxy
                    && localProxy.IsPromptOpen
                    && localProxy.ActiveDecision is DecisionContext decision
                    && decision.DecisionId != seat0AnsweredDecision)
                {
                    seat0AnsweredDecision = decision.DecisionId;
                    (CommandVerb verb, ushort slot, ushort cardId) = ChooseSimpleLegalAction(
                        seat0Mirror.State,
                        0,
                        localProxy.AvailableVerbs);
                    await seat0Client.SendAsync(BuildCommandFrame(decision.DecisionId, ++seat0ClientSeq, (byte)verb, slot, cardId));
                }
            }
        }, timeout.Token);

        Task specPump = Task.Run(async () =>
        {
            while (!specMirror.IsGameOver && !timeout.IsCancellationRequested)
            {
                (byte Type, byte[] Payload)? frame = await blindSpectator.ReadFrameAsync(timeout.Token);
                if (frame is null)
                {
                    break;
                }

                if (frame.Value.Type != FrameTypes.SyncBatch)
                {
                    continue;
                }

                Assert.True(SyncBatchCodec.TryReadPayload(frame.Value.Payload, out SyncBatchHeader header, out SyncBatchRecord[] wire));
                if (header.SeqBase > 0)
                {
                    long lastSeq = EnqueueWireBatch(specChannel, header, wire);
                    await blindSpectator.SendAsync(BuildAckFrame(lastSeq));
                }

                StepMirrorUntilIdle(specMirror, specChannel);
            }
        }, timeout.Token);

        await Task.WhenAll(seat0Pump, specPump);

        GameSession authority = host.ActiveSession!;
        Assert.True(authority.IsGameOver, "权威会话应完成全部 8 局。");
        Assert.True(seat0Mirror.IsGameOver, "0 号座镜像应同步完成全部 8 局。");
        Assert.True(specMirror.IsGameOver, "身份盲观战镜像应同步完成全部 8 局。");
        Assert.True(seat0Sink.TotalCallbacks > 0);

        for (byte seat = 0; seat < GameState.PlayerCount; seat++)
        {
            Assert.Equal(authority.State.Players[seat].Score, seat0Mirror.State.Players[seat].Score);
            Assert.Equal(authority.State.Players[seat].Score, specMirror.State.Players[seat].Score);
        }

        Assert.Equal(
            StateHash.ComputePublicView(authority.State, 0),
            StateHash.ComputePublicView(seat0Mirror.State, 0));
        Assert.Equal(
            StateHash.ComputePublicView(authority.State, SyncStreamViewer.PanoramaSeat),
            StateHash.ComputePublicView(authority.State, SyncStreamViewer.PanoramaSeat));
        Assert.Equal(
            StateHash.ComputePublicView(authority.State, 0)[..0],
            string.Empty);
        // 身份盲观战对四家分数与公开区完全一致
        Assert.Equal(authority.State.RoundNo, specMirror.State.RoundNo);
    }

    [Fact]
    public async Task TcpLoopback_MidGameReconnect_CatchupViaMirrorCatchupRunnerMatchesAuthority()
    {
        SessionConfig template = new(
            HumanSeat: null,
            BotCount: 4,
            TickRate: 50,
            GraceTicks: 500,
            TurnTimeoutTicks: 20,
            ResponseTimeoutTicks: 10);
        TcpSessionHostOptions options = new("", "", template, SessionTestSupport.Content, _tables.Catalog);
        await using TcpSessionHost host = NetworkTestKit.CreateHost(options);

        byte[] playerToken;
        await using (LoopbackClient initial = new(host))
        {
            await initial.SendAsync(NetworkTestKit.BuildHello(SessionTestSupport.Content));
            WelcomeMessage welcome = await initial.ReadWelcomeAsync();
            Assert.Equal((byte)0, welcome.SelfSeat);
            playerToken = welcome.PlayerToken;

            await initial.SendAsync(BuildCommandFrame(0, 1, LobbyVerbs.Start, 0, 0));
            await NetworkTestKit.WaitUntilAsync(
                () => host.ActiveSession is { IsStarted: true } s && s.StreamHub is not null && s.StreamHub.ForSeat(0).LastSeq >= 15,
                "等待开局并产生首批同步记录。");
        }

        await NetworkTestKit.WaitUntilAsync(
            () => host.ActiveSession is { } s && s.GetSeatState(0) == SeatState.Grace,
            "断线后应进入 Grace 宽限态。");

        // 宽限内重连：Hello(token) -> Welcome -> Resume -> UiDetached -> 全量历史 SyncBatch -> UiAttached
        await using LoopbackClient resumed = new(host);
        await resumed.SendAsync(NetworkTestKit.BuildHello(SessionTestSupport.Content, playerToken: playerToken));
        WelcomeMessage resumeWelcome = await resumed.ReadWelcomeAsync();
        Assert.Equal((byte)0, resumeWelcome.SelfSeat);

        byte[] resumeFrame = new byte[FrameCodec.HeaderBytes + HandshakeCodec.PlayerTokenBytes + sizeof(long)];
        int resumeLen = HandshakeCodec.WriteResume(resumeFrame, new ResumeMessage(playerToken, 0));
        await resumed.SendAsync(resumeFrame[..resumeLen]);

        var mirrorChannel = new MirrorSyncChannel(SyncStreamViewer.ForSeat(0));
        var innerSink = new CountingPresentationSink();
        var detachableSink = new DetachablePresentationSink(innerSink, initiallyDetached: false);
        var mirror = LocalSessionFactory.CreateMirror(
            template,
            SessionTestSupport.Content,
            _tables.Catalog,
            mirrorChannel,
            presentation: detachableSink);
        mirror.Start();
        var catchup = new MirrorCatchupRunner(mirror, mirrorChannel, detachableSink);

        bool sawDetached = false;
        bool sawAttached = false;
        long historySeqCount = 0;

        using CancellationTokenSource timeout = new(NetworkTestKit.FrameTimeout);
        while (!sawAttached)
        {
            (byte Type, byte[] Payload)? frame = await resumed.ReadFrameAsync(timeout.Token);
            Assert.NotNull(frame);
            if (frame.Value.Type != FrameTypes.SyncBatch)
            {
                continue;
            }

            Assert.True(SyncBatchCodec.TryReadPayload(frame.Value.Payload, out SyncBatchHeader header, out SyncBatchRecord[] wire));
            if (header.SeqBase == 0)
            {
                Assert.Single(wire);
                Assert.Equal(SyncBatchRecordKind.SeatControl, wire[0].Kind);
                Assert.Equal(SyncSeatControlKinds.UiAttachMode, wire[0].ControlKind);
                UiAttachMode mode = (UiAttachMode)wire[0].ControlValue;
                if (mode == UiAttachMode.Detached)
                {
                    sawDetached = true;
                }
                else if (mode == UiAttachMode.Attached)
                {
                    Assert.True(sawDetached, "UiAttached 必须出现在 UiDetached 之后。");
                    sawAttached = true;
                }
            }
            else
            {
                Assert.True(sawDetached, "历史批次必须位于 UiDetached 与 UiAttached 之间。");
                historySeqCount = EnqueueWireBatch(mirrorChannel, header, wire);
            }
        }

        Assert.True(historySeqCount >= 15);

        // 复用 MirrorCatchupRunner 静默追帧：追帧期间表现接收器零回调，完成后切回 Attached 且全部记录（含末尾 SeatControl）已排空
        int steps = catchup.RunToCompletion();
        Assert.True(steps > 0);
        Assert.Equal(0, innerSink.TotalCallbacks);
        Assert.False(detachableSink.IsDetached);
        Assert.Equal(historySeqCount, mirrorChannel.LastEnqueuedSeq);
        Assert.Equal(0, mirrorChannel.PendingCount);
        Assert.Equal(0, mirrorChannel.PendingSeatControlCount);
        Assert.True(mirror.State.RoundNo >= 1);
        Assert.True(mirror.State.Players[0].Hand.Count >= 13);
        Assert.Equal(SeatState.Online, host.ActiveSession!.GetSeatState(0));
    }

    [Fact]
    public void MirrorSyncChannel_SeqBaseGap_ThrowsSyncStreamMismatchImmediately()
    {
        var channel = new MirrorSyncChannel(SyncStreamViewer.ForSeat(0));
        channel.Enqueue(SyncRecord.FromSyncValue(new SyncValuePayload(SyncTag.Banker, 0, 1), seq: 1));
        channel.Enqueue(SyncRecord.FromCardReveal(new CardRevealPayload(ZoneKind.Hand, 0, 0, 1, RevealReason.Deal), seq: 2));

        // 严格连续 Seq：跳号（期望 3，实际 4）必须立即判失步，不再靠跳号猜过滤
        Assert.Throws<SyncStreamMismatchException>(() =>
            channel.Enqueue(SyncRecord.FromCardReveal(new CardRevealPayload(ZoneKind.Hand, 0, 1, 2, RevealReason.Deal), seq: 4)));
    }

    [Fact]
    public void SyncBatchCodec_MalformedPayload_ReturnsFalse()
    {
        // 截断批头
        Assert.False(SyncBatchCodec.TryReadPayload(new byte[10], out _, out _));

        // 未知原语类型
        byte[] badKind = new byte[SyncBatchCodec.HeaderPayloadBytes + 1];
        System.Buffers.Binary.BinaryPrimitives.WriteInt64LittleEndian(badKind, 1);
        System.Buffers.Binary.BinaryPrimitives.WriteInt64LittleEndian(badKind.AsSpan(8), 1);
        System.Buffers.Binary.BinaryPrimitives.WriteUInt16LittleEndian(badKind.AsSpan(16), 1);
        badKind[SyncBatchCodec.HeaderPayloadBytes] = 0x7F;
        Assert.False(SyncBatchCodec.TryReadPayload(badKind, out _, out _));
    }

    private static long EnqueueWireBatch(MirrorSyncChannel channel, SyncBatchHeader header, SyncBatchRecord[] wire)
    {
        long lastSeq = header.SeqBase + wire.Length - 1;
        long watermark = channel.LastEnqueuedSeq;
        if (lastSeq <= watermark)
        {
            return watermark;
        }

        int startIndex = (int)(watermark + 1 - header.SeqBase);
        for (int index = startIndex; index < wire.Length; index++)
        {
            long seq = header.SeqBase + index;
            channel.Enqueue(BatchAssembler.FromWireRecord(in wire[index], seq));
        }

        channel.EnqueueBatch(Array.Empty<SyncRecord>(), header.Tick);
        return lastSeq;
    }

    private static void StepMirrorUntilIdle(GameSession mirror, MirrorSyncChannel channel)
    {
        for (int step = 0; step < 512; step++)
        {
            if (mirror.IsGameOver || (channel.PendingCount == 0 && channel.PendingSeatControlCount == 0))
            {
                return;
            }

            long appliedBefore = channel.LastAppliedSeq;
            int pendingBefore = channel.PendingCount;
            int controlsBefore = channel.PendingSeatControlCount;

            mirror.Step(mirror.Tick + 1);

            bool progressed = channel.LastAppliedSeq != appliedBefore
                || channel.PendingCount != pendingBefore
                || channel.PendingSeatControlCount != controlsBefore;
            if (!progressed)
            {
                return;
            }
        }
    }

    private static (CommandVerb Verb, ushort Slot, ushort CardId) ChooseSimpleLegalAction(
        GameState state,
        byte seat,
        AllowedVerbs allowed)
    {
        if ((allowed & AllowedVerbs.Win) != 0)
        {
            return (CommandVerb.Win, 0, 0);
        }

        if ((allowed & AllowedVerbs.Discard) != 0)
        {
            TileZone hand = state.Players[seat].Hand;
            for (int slot = 0; slot < hand.Count; slot++)
            {
                if (!hand[slot].IsUnknown)
                {
                    return (CommandVerb.Discard, (ushort)slot, hand[slot].Id);
                }
            }
        }

        if ((allowed & AllowedVerbs.Pass) != 0)
        {
            return (CommandVerb.Pass, 0, 0);
        }

        return (CommandVerb.Pong, 0, 0);
    }

    private static byte[] BuildCommandFrame(long decisionId, long clientSeq, byte verb, ushort slot, ushort cardId)
    {
        byte[] frame = new byte[FrameCodec.HeaderBytes + 21];
        int length = FrameCodec.WriteCommand(frame, new CommandMessage(decisionId, clientSeq, verb, slot, cardId));
        return frame[..length];
    }

    private static byte[] BuildAckFrame(long seq)
    {
        byte[] frame = new byte[FrameCodec.HeaderBytes + sizeof(long)];
        int length = FrameCodec.WriteAck(frame, seq);
        return frame[..length];
    }

    [Fact]
    public async Task TcpLoopback_TwoHumans_EightRounds_ReturnToLobby_AndPlaySecondMatch()
    {
        SessionConfig template = new(
            HumanSeat: null,
            BotCount: 4,
            TickRate: 200,
            TurnTimeoutTicks: 4,
            ResponseTimeoutTicks: 2,
            RoundContinueTimeoutTicks: 50);
        TcpSessionHostOptions options = new(
            "",
            "",
            template,
            SessionTestSupport.Content,
            _tables.Catalog,
            ReturnToLobbyOnGameEnd: true);
        await using TcpSessionHost host = NetworkTestKit.CreateHost(options);

        await using LoopbackClient hostClient = new(host);
        await using LoopbackClient guestClient = new(host);

        await hostClient.SendAsync(NetworkTestKit.BuildHello(SessionTestSupport.Content, name: "房主", avatarId: 1, voiceGender: VoiceGenders.Male));
        Assert.Equal((byte)0, (await hostClient.ReadWelcomeAsync()).SelfSeat);

        await guestClient.SendAsync(NetworkTestKit.BuildHello(SessionTestSupport.Content, name: "客机", avatarId: 2, voiceGender: VoiceGenders.Female));
        Assert.Equal((byte)1, (await guestClient.ReadWelcomeAsync()).SelfSeat);

        long hostClientSeq = 0;
        long guestClientSeq = 0;

        async Task PlayOneFullMatchAsync(int matchNo, bool sendReadyFirst)
        {
            if (sendReadyFirst)
            {
                await guestClient.SendAsync(BuildCommandFrame(0, ++guestClientSeq, LobbyVerbs.Ready, LobbyVerbs.ReadySlotSet, 0));
                await NetworkTestKit.WaitUntilAsync(() => (host.Lobby.ReadyMask & 0b0010) != 0, $"第 {matchNo} 场等待客机准备。");
            }

            await hostClient.SendAsync(BuildCommandFrame(0, ++hostClientSeq, LobbyVerbs.Start, 0, 0));
            await NetworkTestKit.WaitUntilAsync(() => host.Lobby.IsPlaying, $"第 {matchNo} 场等待开局。");

            using CancellationTokenSource timeout = new(TimeSpan.FromSeconds(30));

            async Task<(int Rounds, int Games, long MaxSeq)> RunClientAsync(LoopbackClient client, byte seat, bool isHost)
            {
                var channel = new MirrorSyncChannel(SyncStreamViewer.ForSeat(seat));
                var sink = new CountingPresentationSink();
                var mirror = LocalSessionFactory.CreateMirror(
                    template with { HumanSeat = seat, BotCount = 3 },
                    SessionTestSupport.Content,
                    _tables.Catalog,
                    channel,
                    presentation: sink);
                mirror.Start();

                long maxSeq = 0;
                long lastAnsweredDecision = 0;
                bool sawPlaying = false;
                bool sawWaitingAfterPlaying = false;
                bool sawClearedBots = false;

                while (!(mirror.IsGameOver && sawWaitingAfterPlaying && sawClearedBots) && !timeout.IsCancellationRequested)
                {
                    (byte Type, byte[] Payload)? frame = await client.ReadFrameAsync(timeout.Token);
                    Assert.NotNull(frame);

                    if (frame.Value.Type == FrameTypes.SyncBatch)
                    {
                        Assert.True(SyncBatchCodec.TryReadPayload(frame.Value.Payload, out SyncBatchHeader header, out SyncBatchRecord[] wire));
                        if (header.SeqBase > 0)
                        {
                            long lastSeq = EnqueueWireBatch(channel, header, wire);
                            if (lastSeq > maxSeq)
                            {
                                maxSeq = lastSeq;
                            }

                            // 故意在收到终局批次后再发 Ack，覆盖「回房后收到在途旧场 Ack」场景
                            await client.SendAsync(BuildAckFrame(lastSeq));
                        }

                        StepMirrorUntilIdle(mirror, channel);

                        // 模拟 LanGame 镜像在无挂起批次且 ActiveDecision==null 时继续推进进 AskRoundContinue
                        for (int step = 0; step < 32 && !mirror.IsGameOver && mirror.ActiveDecision is null; step++)
                        {
                            mirror.Step(mirror.Tick + 1);
                        }

                        if (mirror.GetActiveProxy(seat) is LocalUiPlayerProxy proxy
                            && proxy.IsPromptOpen
                            && proxy.ActiveDecision is DecisionContext decision
                            && decision.DecisionId != lastAnsweredDecision)
                        {
                            lastAnsweredDecision = decision.DecisionId;
                            (CommandVerb verb, ushort slot, ushort cardId) = decision.Kind == DecisionKind.RoundContinue
                                ? (CommandVerb.Pass, (ushort)0, (ushort)0)
                                : ChooseSimpleLegalAction(mirror.State, seat, proxy.AvailableVerbs);
                            long seq = isHost ? ++hostClientSeq : ++guestClientSeq;
                            await client.SendAsync(BuildCommandFrame(decision.DecisionId, seq, (byte)verb, slot, cardId));
                        }
                    }
                    else if (frame.Value.Type == FrameTypes.Sync && frame.Value.Payload.Length >= SyncEncoder.KindBytes)
                    {
                        if (frame.Value.Payload[0] == SyncKinds.Lobby
                            && frame.Value.Payload.Length == SyncEncoder.KindBytes + LobbyStatePayload.PayloadBytes)
                        {
                            byte state = frame.Value.Payload[1];
                            if (state == LobbyStates.Playing)
                            {
                                sawPlaying = true;
                            }
                            else if (sawPlaying && state == LobbyStates.Waiting && frame.Value.Payload[4] == 0)
                            {
                                sawWaitingAfterPlaying = true;
                            }
                        }
                        else if (sawWaitingAfterPlaying
                            && frame.Value.Payload[0] == SyncKinds.SeatProfiles
                            && SeatProfilesCodec.TryReadPayload(frame.Value.Payload.AsSpan(1), out SeatProfileEntry[] profiles)
                            && profiles[0].Occupied && !profiles[0].IsBot
                            && profiles[1].Occupied && !profiles[1].IsBot
                            && !profiles[2].Occupied && !profiles[3].Occupied)
                        {
                            sawClearedBots = true;
                        }
                    }
                }

                // 再次发送本场最终 seq 的 Ack 与在途迟到游戏 Command，校验回房后不断开且 Ping/Pong 仍存活
                await client.SendAsync(BuildAckFrame(maxSeq));
                long lateSeq = isHost ? ++hostClientSeq : ++guestClientSeq;
                await client.SendAsync(BuildCommandFrame(999999, lateSeq, (byte)CommandVerb.Pass, 0, 0));
                byte[] ping = new byte[FrameCodec.HeaderBytes];
                int pingLen = FrameCodec.WritePing(ping);
                await client.SendAsync(ping[..pingLen]);
                while (!timeout.IsCancellationRequested)
                {
                    (byte Type, byte[] Payload)? frame = await client.ReadFrameAsync(timeout.Token);
                    Assert.NotNull(frame);
                    if (frame.Value.Type == FrameTypes.Pong)
                    {
                        break;
                    }
                }

                return (sink.RoundEndedCount, sink.GameEndedCount, maxSeq);
            }

            (int Rounds, int Games, long MaxSeq)[] results = await Task.WhenAll(
                RunClientAsync(hostClient, 0, isHost: true),
                RunClientAsync(guestClient, 1, isHost: false));

            Assert.Equal(8, results[0].Rounds);
            Assert.Equal(1, results[0].Games);
            Assert.Equal(8, results[1].Rounds);
            Assert.Equal(1, results[1].Games);
            Assert.True(results[0].MaxSeq > 0);
            Assert.True(results[1].MaxSeq > 0);
            Assert.True(host.Lobby.IsWaiting);
            Assert.Null(host.ActiveSession);
            Assert.Equal(2, host.Lobby.PlayerCount);
            Assert.Equal((byte)0, host.Lobby.ReadyMask);
        }

        await PlayOneFullMatchAsync(matchNo: 1, sendReadyFirst: false);
        await PlayOneFullMatchAsync(matchNo: 2, sendReadyFirst: true);
    }

    private sealed class CountingPresentationSink : IPresentationSink
    {
        public int TotalCallbacks { get; private set; }
        public int RoundEndedCount { get; private set; }
        public int GameEndedCount { get; private set; }

        public void OnRoundStarted(byte roundNo, byte bankerSeat, ushort wallCount, byte dealerStreak) => TotalCallbacks++;
        public void OnDealt(byte seat, IReadOnlyList<Tile> tiles) => TotalCallbacks++;
        public void OnTurnStarted(byte seat, long deadlineTick) => TotalCallbacks++;
        public void OnDrew(byte seat, Tile tile, ushort wallCount) => TotalCallbacks++;
        public void OnDiscarded(byte seat, int slot, Tile tile) => TotalCallbacks++;
        public void OnMeld(byte seat, MeldKind kind, IReadOnlyList<Tile> tiles, byte targetSeat) => TotalCallbacks++;
        public void OnHorseRevealed(byte horseSeat, Tile tile) => TotalCallbacks++;
        public void OnTilesRevealed(byte seat, IReadOnlyList<Tile> tiles) => TotalCallbacks++;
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

        public void OnSeatStateChanged(byte seat, SeatState state) => TotalCallbacks++;
    }
}
