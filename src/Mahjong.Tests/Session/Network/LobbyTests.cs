using Mahjong.Core.Content.Tables;
using Mahjong.Core.Flow;
using Mahjong.Core.Protocol;
using Mahjong.Session;
using Mahjong.Session.Network;
using Mahjong.Session.Settings;
using Mahjong.Tests.Content.Tables;
using Mahjong.Tests.Session.Support;
using Xunit;

namespace Mahjong.Tests.Session.Network;

/// <summary>
/// 大厅面（A6/C6）：五字段 <c>Sync kind 4</c>、房主座位、Ready 幂等、两条开局路径
/// （房主 Start / 四座全 Ready）、<c>HumanSeats</c> 与 <c>BotCount = 4 − Players</c> 派生、
/// 状态机 Waiting→Playing→Closed，以及大厅设置仅 Waiting 可改（观战上限可降到 0 关闭、已有观战保留）。命令 6/7 由大厅消费，不进会话 Submit。
/// </summary>
[Collection("network-loopback")]
public sealed class LobbyTests
{
    private readonly TableCatalogFixture _tables;

    public LobbyTests(TableCatalogFixture tables) => _tables = tables;

    [Fact]
    public void Snapshot_HasSixFieldsAndStartsWaiting()
    {
        LobbyStatePayload payload = LobbyStatePayload.Empty;

        Assert.Equal(LobbyStates.Waiting, payload.State);
        Assert.Equal((byte)0, payload.Players);
        Assert.Equal(LobbyStatePayload.SeatCount, payload.MaxPlayers);
        Assert.Equal((byte)0, payload.ReadyMask);
        Assert.Equal(LobbyStatePayload.NoHost, payload.HostSeat);
        Assert.Equal((byte)0, payload.SettlingMask);

        byte[] body = new byte[LobbyStatePayload.PayloadBytes];
        payload.WriteTo(body);
        Assert.Equal(new byte[] { LobbyStates.Waiting, 0, LobbyStatePayload.SeatCount, 0, LobbyStatePayload.NoHost, 0 }, body);

        byte[] frame = new byte[32];
        int length = SyncEncoder.Write(frame, SyncKinds.Lobby, body);
        Assert.True(FrameCodec.TryReadFrame(frame.AsSpan(0, length), out byte type, out ReadOnlySpan<byte> syncPayload));
        Assert.Equal(FrameTypes.Sync, type);
        Assert.Equal(SyncKinds.Lobby, syncPayload[0]);
        Assert.Equal(LobbyStatePayload.PayloadBytes, syncPayload.Length - SyncEncoder.KindBytes);
    }

    [Fact]
    public void Join_AssignsHostSeatToFirstPlayerOnly()
    {
        LobbyState lobby = new();

        Assert.True(lobby.Join(2));
        Assert.Equal(1, lobby.PlayerCount);
        Assert.Equal((byte)2, lobby.HostSeat);

        Assert.True(lobby.Join(0));
        Assert.Equal(2, lobby.PlayerCount);
        Assert.Equal((byte)2, lobby.HostSeat);
        Assert.Equal((byte)2, lobby.Snapshot.Players);
        Assert.False(lobby.Join(2));
        Assert.Throws<ArgumentOutOfRangeException>(() => lobby.Join(4));
    }

    [Fact]
    public void Ready_IsIdempotentAndUsesSeatBits()
    {
        LobbyState lobby = new();
        lobby.Join(0);
        lobby.Join(1);

        Assert.True(lobby.SetReady(0, true));
        Assert.False(lobby.SetReady(0, true));
        Assert.Equal((byte)0b0001, lobby.ReadyMask);
        Assert.True(lobby.SetReady(1, true));
        Assert.Equal((byte)0b0011, lobby.ReadyMask);
        Assert.False(lobby.SetReady(2, true));
        Assert.True(lobby.SetReady(1, false));
        Assert.Equal((byte)0b0001, lobby.ReadyMask);
        Assert.Equal((byte)0b0001, lobby.Snapshot.ReadyMask);
    }

    [Fact]
    public void Start_RequiresHostSeatAndAtLeastOnePlayer()
    {
        LobbyState lobby = new();
        LobbyStartPlan captured = default;
        int created = 0;

        GameSession? StartSession(LobbyStartPlan plan)
        {
            captured = plan;
            created++;
            return NetworkSessionFactory.Create(plan.ToSessionConfig(template: null), SessionTestSupport.Content, _tables.Catalog, seed: 42);
        }

        Assert.Equal(LobbyCommandResult.NotLobby, lobby.HandleCommand((byte)CommandVerb.Discard, 0, StartSession, out GameSession? started));
        Assert.Null(started);
        Assert.Equal(LobbyCommandResult.Handled, lobby.HandleCommand(LobbyVerbs.Start, 0, StartSession, out started));
        Assert.Equal(0, created);

        lobby.Join(1);
        lobby.Join(2);
        Assert.Equal(LobbyCommandResult.Handled, lobby.HandleCommand(LobbyVerbs.Start, 2, StartSession, out started));
        Assert.Equal(0, created);
        Assert.False(lobby.IsPlaying);

        Assert.Equal(LobbyCommandResult.StartRequested, lobby.HandleCommand(LobbyVerbs.Start, 1, StartSession, out started));
        Assert.Equal(1, created);
        Assert.NotNull(started);
        Assert.True(lobby.IsPlaying);
        Assert.Equal(new byte[] { 1, 2 }, captured.HumanSeats.OrderBy(seat => seat).ToArray());
        Assert.Equal((byte)2, captured.BotCount);
    }

    [Fact]
    public async Task Start_CreatesSessionWithJoinedHumanSeatsAndBotFill()
    {
        TestSessionHostFactory factory = new();
        TcpSessionHost host = new(Options(), factory, TimeProvider.System, _ => { });
        try
        {
            host.Lobby.Join(0);
            host.Lobby.Join(2);

            Assert.True(host.TryHandleLobbyCommand(LobbyVerbs.Start, 0));

            SessionConfig config = Assert.Single(factory.Configs);
            Assert.Null(config.HumanSeat);
            Assert.Equal(new byte[] { 0, 2 }, config.HumanSeats!.OrderBy(seat => seat).ToArray());
            Assert.Equal((byte)2, config.BotCount);
            Assert.True(Assert.Single(factory.Sessions).IsStarted);
            Assert.True(host.Lobby.IsPlaying);
            Assert.Equal(LobbyStates.Playing, host.Lobby.Snapshot.State);
        }
        finally
        {
            await host.DisposeAsync();
        }
    }

    [Fact]
    public async Task Ready_CancelSlot_ClearsBitAndPreventsAutoStartUntilReReady()
    {
        LobbyState lobby = new();
        int created = 0;

        GameSession? StartSession(LobbyStartPlan plan)
        {
            created++;
            return NetworkSessionFactory.Create(plan.ToSessionConfig(template: null), SessionTestSupport.Content, _tables.Catalog, seed: 42);
        }

        for (byte seat = 0; seat < LobbyStatePayload.SeatCount; seat++)
        {
            Assert.True(lobby.Join(seat));
        }

        // 前三座准备后，座位 1 取消准备（幂等），第 4 座准备不应触发自动开局。
        Assert.Equal(LobbyCommandResult.Handled, lobby.HandleCommand(LobbyVerbs.Ready, 0, StartSession, out _, LobbyVerbs.ReadySlotSet));
        Assert.Equal(LobbyCommandResult.Handled, lobby.HandleCommand(LobbyVerbs.Ready, 1, StartSession, out _, LobbyVerbs.ReadySlotSet));
        Assert.Equal(LobbyCommandResult.Handled, lobby.HandleCommand(LobbyVerbs.Ready, 2, StartSession, out _, LobbyVerbs.ReadySlotSet));
        Assert.Equal((byte)0b0111, lobby.ReadyMask);

        Assert.Equal(LobbyCommandResult.Handled, lobby.HandleCommand(LobbyVerbs.Ready, 1, StartSession, out _, LobbyVerbs.ReadySlotCancel));
        Assert.Equal(LobbyCommandResult.Handled, lobby.HandleCommand(LobbyVerbs.Ready, 1, StartSession, out _, LobbyVerbs.ReadySlotCancel));
        Assert.Equal((byte)0b0101, lobby.ReadyMask);

        Assert.Equal(LobbyCommandResult.Handled, lobby.HandleCommand(LobbyVerbs.Ready, 3, StartSession, out _, LobbyVerbs.ReadySlotSet));
        Assert.Equal((byte)0b1101, lobby.ReadyMask);
        Assert.Equal(0, created);
        Assert.True(lobby.IsWaiting);

        // 座位 1 重新准备后应自动开局。
        Assert.Equal(LobbyCommandResult.StartRequested, lobby.HandleCommand(LobbyVerbs.Ready, 1, StartSession, out GameSession? started, LobbyVerbs.ReadySlotSet));
        Assert.NotNull(started);
        Assert.Equal(1, created);
        Assert.True(lobby.IsPlaying);
        Assert.Equal((byte)0x0F, lobby.ReadyMask);

        // 经 TcpSessionHost.TryHandleLobbyCommand 同样支持取消准备与重新准备自动开局。
        TestSessionHostFactory factory = new();
        TcpSessionHost host = new(Options(), factory, TimeProvider.System, _ => { });
        try
        {
            for (byte seat = 0; seat < LobbyStatePayload.SeatCount; seat++)
            {
                Assert.True(host.Lobby.Join(seat));
            }

            Assert.True(host.TryHandleLobbyCommand(LobbyVerbs.Ready, 0, LobbyVerbs.ReadySlotSet));
            Assert.True(host.TryHandleLobbyCommand(LobbyVerbs.Ready, 1, LobbyVerbs.ReadySlotSet));
            Assert.True(host.TryHandleLobbyCommand(LobbyVerbs.Ready, 1, LobbyVerbs.ReadySlotCancel));
            Assert.Equal((byte)0b0001, host.Lobby.ReadyMask);
            Assert.True(host.TryHandleLobbyCommand(LobbyVerbs.Ready, 2, LobbyVerbs.ReadySlotSet));
            Assert.True(host.TryHandleLobbyCommand(LobbyVerbs.Ready, 3, LobbyVerbs.ReadySlotSet));
            Assert.True(host.Lobby.IsWaiting);
            Assert.Empty(factory.Sessions);

            Assert.True(host.TryHandleLobbyCommand(LobbyVerbs.Ready, 1, LobbyVerbs.ReadySlotSet));
            Assert.True(host.Lobby.IsPlaying);
            Assert.Single(factory.Sessions);
        }
        finally
        {
            await host.DisposeAsync();
        }
    }

    [Fact]
    public async Task AllFourReady_AutoStartsThroughTheSameSessionPath()
    {
        TestSessionHostFactory factory = new();
        TcpSessionHost host = new(Options(), factory, TimeProvider.System, _ => { });
        try
        {
            for (byte seat = 0; seat < LobbyStatePayload.SeatCount; seat++)
            {
                Assert.True(host.Lobby.Join(seat));
                Assert.True(host.TryHandleLobbyCommand(LobbyVerbs.Ready, seat));
            }

            SessionConfig config = Assert.Single(factory.Configs);
            Assert.Null(config.HumanSeat);
            Assert.Equal(new byte[] { 0, 1, 2, 3 }, config.HumanSeats!.OrderBy(seat => seat).ToArray());
            Assert.Equal((byte)0, config.BotCount);
            Assert.True(Assert.Single(factory.Sessions).IsStarted);
            Assert.True(host.Lobby.IsPlaying);
            Assert.Equal((byte)0x0F, host.Lobby.ReadyMask);
        }
        finally
        {
            await host.DisposeAsync();
        }
    }

    [Fact]
    public async Task LobbyStates_GoWaitingThenPlayingThenClosed()
    {
        TestSessionHostFactory factory = new();
        TcpSessionHost host = new(Options(), factory, TimeProvider.System, _ => { });
        try
        {
            host.Lobby.Join(0);
            host.Lobby.Join(1);
            Assert.True(host.TryHandleLobbyCommand(LobbyVerbs.Ready, 0));
            Assert.Equal((byte)0b0001, host.Lobby.ReadyMask);
            Assert.True(host.Lobby.IsWaiting);

            Assert.True(host.TryHandleLobbyCommand(LobbyVerbs.Start, 0));
            Assert.True(host.Lobby.IsPlaying);
            Assert.False(host.Lobby.Join(2));
            Assert.False(host.Lobby.SetReady(1, false));

            host.Lobby.Close();
            Assert.True(host.Lobby.IsClosed);
            Assert.Equal(LobbyStates.Closed, host.Lobby.Snapshot.State);
            Assert.False(host.Lobby.Join(3));
        }
        finally
        {
            await host.DisposeAsync();
        }
    }

    [Fact]
    public async Task UpdateLobbySettings_AppliesOnlyWhileWaiting()
    {
        TcpSessionHost host = new(Options(), new TestSessionHostFactory(), TimeProvider.System, _ => { });
        try
        {
            Assert.True(host.TryUpdateLobbySettings(4, true));
            host.Pump();

            Assert.True(host.Spectators.TryAdd(1, 0, false, out _));
            Assert.True(host.Spectators.TryAdd(2, 0, false, out _));
            Assert.True(host.Spectators.TryAdd(3, 0, false, out _));
            Assert.True(host.Spectators.TryAdd(4, 0, false, out _));
            Assert.False(host.Spectators.TryAdd(5, 0, false, out _));

            // 上限可降到当前观战数以下或 0：已有槽位不因降限被移除，只有此后的 TryAdd 受阻（T-4 §6）。
            SpectatorDirectory directory = new(4);
            for (long connectionId = 1; connectionId <= 4; connectionId++)
            {
                Assert.True(directory.TryAdd(connectionId, 0, false, out _));
            }

            Assert.False(directory.TryAdd(5, 0, false, out _));
            Assert.True(directory.TrySetLimit(0));
            Assert.Equal(4, directory.Count);
            Assert.False(directory.TryAdd(5, 0, false, out _));
            Assert.True(directory.TryRemove(1, SpectatorLeaveReason.Disconnected, out _));
            Assert.Equal(3, directory.Count);
            Assert.False(directory.TryAdd(5, 0, false, out _));

            // 低于当前数（3）也接受，已有 3 个保留。
            Assert.True(directory.TrySetLimit(2));
            Assert.Equal(3, directory.Count);
            Assert.False(directory.TryAdd(5, 0, false, out _));

            // 升限后新槽可入，Id 仍按单调分配（不复用已释放的 1）。
            Assert.True(directory.TrySetLimit(5));
            Assert.True(directory.TryAdd(5, 0, false, out SpectatorSlot admitted));
            Assert.Equal(4, directory.Count);
            Assert.Equal((byte)5, admitted.Id);
            Assert.Throws<ArgumentOutOfRangeException>(() => directory.TrySetLimit(-1));
            Assert.Throws<ArgumentOutOfRangeException>(() => directory.TrySetLimit(SpectatorDirectory.MaxLimit + 1));

            // 宿主接线：已有槽位时降到 0 也接受并在下一拍生效；此后新观战被拒（握手 role=1 据此落 Reject 7）。
            Assert.True(host.TryUpdateLobbySettings(0, null));
            host.Pump();
            Assert.Equal(0, host.Spectators.Count);
            Assert.False(host.Spectators.TryAdd(9, 0, false, out _));
            Assert.True(host.TryUpdateLobbySettings(3, null));
            host.Pump();
            Assert.True(host.Spectators.TryAdd(9, 0, false, out _));

            Assert.Throws<ArgumentOutOfRangeException>(() => host.TryUpdateLobbySettings(-1, null));
            Assert.Throws<ArgumentOutOfRangeException>(() => host.TryUpdateLobbySettings(SpectatorDirectory.MaxLimit + 1, null));

            host.Lobby.Join(0);
            Assert.True(host.TryHandleLobbyCommand(LobbyVerbs.Start, 0));
            Assert.False(host.TryUpdateLobbySettings(8, null));
        }
        finally
        {
            await host.DisposeAsync();
        }
    }

    [Fact]
    public async Task SeatProfiles_BroadcastOnJoinAndAssignBotsOnStart()
    {
        await using TcpSessionHost host = NetworkTestKit.CreateHost(Options());
        await using LoopbackClient hostClient = new(host);
        await using LoopbackClient guestClient = new(host);

        await hostClient.SendAsync(NetworkTestKit.BuildHello(
            SessionTestSupport.Content,
            name: "房主甲",
            avatarId: 3,
            voiceGender: VoiceGenders.Male));
        _ = await hostClient.ReadWelcomeAsync();

        await guestClient.SendAsync(NetworkTestKit.BuildHello(
            SessionTestSupport.Content,
            name: "嘉宾乙",
            avatarId: 9,
            voiceGender: VoiceGenders.Female));
        _ = await guestClient.ReadWelcomeAsync();

        static async Task<SeatProfileEntry[]> WaitForProfilesAsync(LoopbackClient client, Func<SeatProfileEntry[], bool> predicate)
        {
            using CancellationTokenSource timeout = new(NetworkTestKit.FrameTimeout);
            while (true)
            {
                (byte Type, byte[] Payload)? frame = await client.ReadFrameAsync(timeout.Token);
                Assert.NotNull(frame);
                if (frame.Value.Type == FrameTypes.Sync
                    && frame.Value.Payload.Length >= SyncEncoder.KindBytes
                    && frame.Value.Payload[0] == SyncKinds.SeatProfiles
                    && SeatProfilesCodec.TryReadPayload(frame.Value.Payload.AsSpan(1), out SeatProfileEntry[] entries)
                    && predicate(entries))
                {
                    return entries;
                }
            }
        }

        SeatProfileEntry[] lobbyProfiles = await WaitForProfilesAsync(
            hostClient,
            p => p[0].Occupied && p[1].Occupied && !p[2].Occupied && !p[3].Occupied);
        Assert.Equal("房主甲", lobbyProfiles[0].Name);
        Assert.Equal((ushort)3, lobbyProfiles[0].AvatarId);
        Assert.Equal(VoiceGenders.Male, lobbyProfiles[0].VoiceGender);
        Assert.False(lobbyProfiles[0].IsBot);
        Assert.Equal("嘉宾乙", lobbyProfiles[1].Name);
        Assert.Equal((ushort)9, lobbyProfiles[1].AvatarId);
        Assert.Equal(VoiceGenders.Female, lobbyProfiles[1].VoiceGender);
        Assert.False(lobbyProfiles[1].IsBot);

        await hostClient.SendAsync(Mahjong.Tests.Session.Reconnect.ResumeReplayTests.BuildCommand(0, 1, LobbyVerbs.Start));

        SeatProfileEntry[] startedProfiles = await WaitForProfilesAsync(
            guestClient,
            p => p.All(entry => entry.Occupied));
        Assert.Equal("房主甲", startedProfiles[0].Name);
        Assert.Equal("嘉宾乙", startedProfiles[1].Name);
        HashSet<string> usedNames = new(StringComparer.Ordinal) { startedProfiles[0].Name, startedProfiles[1].Name };
        for (int seat = 2; seat < 4; seat++)
        {
            Assert.True(startedProfiles[seat].IsBot);
            Assert.False(string.IsNullOrWhiteSpace(startedProfiles[seat].Name));
            Assert.InRange(startedProfiles[seat].AvatarId, (ushort)1, (ushort)18);
            Assert.Equal(VoiceGenders.ForAvatar(startedProfiles[seat].AvatarId), startedProfiles[seat].VoiceGender);
            Assert.Contains(startedProfiles[seat].Name, BotNamePool.ForVoiceGender(startedProfiles[seat].VoiceGender));
            Assert.True(usedNames.Add(startedProfiles[seat].Name));
        }
    }

    [Fact]
    public async Task ReturnToLobbyOnGameEnd_ResetsToWaitingKeepsConnectionsAndAllowsSecondMatch()
    {
        SessionConfig template = new(
            HumanSeat: null,
            BotCount: 4,
            TickRate: 255,
            TurnTimeoutTicks: 1,
            ResponseTimeoutTicks: 1,
            GraceTicks: 1);
        TcpSessionHostOptions options = new(
            "",
            "",
            template,
            SessionTestSupport.Content,
            _tables.Catalog,
            ReturnToLobbyOnGameEnd: true);
        await using TcpSessionHost host = NetworkTestKit.CreateHost(options, factory: new FastGameSessionFactory());
        await using LoopbackClient hostClient = new(host);
        await using LoopbackClient guestClient = new(host);

        await hostClient.SendAsync(NetworkTestKit.BuildHello(SessionTestSupport.Content, name: "房主", avatarId: 1, voiceGender: VoiceGenders.Male));
        _ = await hostClient.ReadWelcomeAsync();
        await guestClient.SendAsync(NetworkTestKit.BuildHello(SessionTestSupport.Content, name: "嘉宾", avatarId: 2, voiceGender: VoiceGenders.Female));
        _ = await guestClient.ReadWelcomeAsync();

        // 开第 1 场并等待打完 8 局后回到 Waiting（连接保活、Ready 清零、Bot 档案清空）
        await hostClient.SendAsync(Mahjong.Tests.Session.Reconnect.ResumeReplayTests.BuildCommand(0, 1, LobbyVerbs.Start));
        await NetworkTestKit.WaitUntilAsync(() => host.Lobby.IsPlaying, "等待第 1 场开始。");

        static async Task<long> VerifyMatchThenReturnToWaitingAsync(LoopbackClient client)
        {
            bool sawFirstBatchSeq1 = false;
            long maxSeq = 0;
            bool sawWaitingAfterPlaying = false;
            bool sawClearedBots = false;
            bool sawPlaying = false;
            using CancellationTokenSource timeout = new(NetworkTestKit.FrameTimeout);
            while (!sawFirstBatchSeq1 || !sawWaitingAfterPlaying || !sawClearedBots)
            {
                (byte Type, byte[] Payload)? frame = await client.ReadFrameAsync(timeout.Token);
                Assert.NotNull(frame);
                if (frame.Value.Type == FrameTypes.SyncBatch
                    && SyncBatchCodec.TryReadPayload(frame.Value.Payload, out SyncBatchHeader header, out _)
                    && header.SeqBase > 0)
                {
                    if (!sawFirstBatchSeq1)
                    {
                        Assert.Equal(1, header.SeqBase);
                        sawFirstBatchSeq1 = true;
                    }

                    long batchEnd = header.SeqBase + header.Count - 1;
                    if (batchEnd > maxSeq)
                    {
                        maxSeq = batchEnd;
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

            return maxSeq;
        }

        long[] match1MaxSeq = await Task.WhenAll(
            VerifyMatchThenReturnToWaitingAsync(hostClient),
            VerifyMatchThenReturnToWaitingAsync(guestClient));

        await NetworkTestKit.WaitUntilAsync(() => host.Lobby.IsWaiting && host.ActiveSession is null, "等待第 1 场终局返回房间。");
        Assert.Equal(2, host.Lobby.PlayerCount);
        Assert.Equal((byte)0, host.Lobby.ReadyMask);
        Assert.Equal((byte)0b0011, host.Lobby.SettlingMask);
        Assert.False(host.Lobby.IsClosed);

        // 硬防御：仍有其他座位处于结算中时，房主 Start 被拒绝（同时清除房主自身结算位）。
        await hostClient.SendAsync(Mahjong.Tests.Session.Reconnect.ResumeReplayTests.BuildCommand(0, 2, LobbyVerbs.Start));
        await NetworkTestKit.WaitUntilAsync(() => (host.Lobby.SettlingMask & 0b0001) == 0, "等待房主自身结算位清除。");
        Assert.True(host.Lobby.IsWaiting);
        Assert.Equal((byte)0b0010, host.Lobby.SettlingMask);

        // 嘉宾发送返回房间（slot=3），清除自身结算位。
        await guestClient.SendAsync(Mahjong.Tests.Session.Reconnect.ResumeReplayTests.BuildCommand(0, 1, LobbyVerbs.Ready, LobbyVerbs.ReadySlotReturnToLobby));
        await NetworkTestKit.WaitUntilAsync(() => host.Lobby.SettlingMask == 0, "等待嘉宾结算位清除。");

        // 模拟客户端在终局回房后发出在途的旧场 Ack：不得被 ack-out-of-range 踢断
        static async Task SendAckAndVerifyPingAliveAsync(LoopbackClient client, long ackSeq)
        {
            byte[] ack = new byte[FrameCodec.HeaderBytes + sizeof(long)];
            int ackLen = FrameCodec.WriteAck(ack, ackSeq);
            await client.SendAsync(ack[..ackLen]);

            byte[] ping = new byte[FrameCodec.HeaderBytes];
            int pingLen = FrameCodec.WritePing(ping);
            await client.SendAsync(ping[..pingLen]);

            using CancellationTokenSource timeout = new(NetworkTestKit.FrameTimeout);
            while (true)
            {
                (byte Type, byte[] Payload)? frame = await client.ReadFrameAsync(timeout.Token);
                Assert.NotNull(frame);
                if (frame.Value.Type == FrameTypes.Pong)
                {
                    return;
                }
            }
        }

        Assert.True(match1MaxSeq[0] > 0);
        Assert.True(match1MaxSeq[1] > 0);
        await Task.WhenAll(
            SendAckAndVerifyPingAliveAsync(hostClient, match1MaxSeq[0]),
            SendAckAndVerifyPingAliveAsync(guestClient, match1MaxSeq[1]));

        // 嘉宾准备，房主开第 2 场：原连接继续从 seqBase == 1 推流，新场 Ack 同样正常
        await guestClient.SendAsync(Mahjong.Tests.Session.Reconnect.ResumeReplayTests.BuildCommand(0, 2, LobbyVerbs.Ready));
        await NetworkTestKit.WaitUntilAsync(() => (host.Lobby.ReadyMask & 0b0010) != 0, "等待嘉宾准备。");
        await hostClient.SendAsync(Mahjong.Tests.Session.Reconnect.ResumeReplayTests.BuildCommand(0, 3, LobbyVerbs.Start));
        await NetworkTestKit.WaitUntilAsync(() => host.Lobby.IsPlaying, "等待第 2 场开始。");

        static async Task<long> WaitForFirstSyncBatchSeqBaseAsync(LoopbackClient client)
        {
            using CancellationTokenSource timeout = new(NetworkTestKit.FrameTimeout);
            while (true)
            {
                (byte Type, byte[] Payload)? frame = await client.ReadFrameAsync(timeout.Token);
                Assert.NotNull(frame);
                if (frame.Value.Type == FrameTypes.SyncBatch
                    && SyncBatchCodec.TryReadPayload(frame.Value.Payload, out SyncBatchHeader header, out _)
                    && header.SeqBase > 0)
                {
                    return header.SeqBase;
                }
            }
        }

        Assert.Equal(1, await WaitForFirstSyncBatchSeqBaseAsync(hostClient));
        Assert.Equal(1, await WaitForFirstSyncBatchSeqBaseAsync(guestClient));
        await Task.WhenAll(
            SendAckAndVerifyPingAliveAsync(hostClient, 1),
            SendAckAndVerifyPingAliveAsync(guestClient, 1));
    }

    [Fact]
    public void SettlingMask_BlocksStartAndClearsOnReturnReadyOrLeave()
    {
        LobbyState lobby = new();
        lobby.Join(0);
        lobby.Join(1);
        lobby.ResetToWaiting(markSeatedAsSettling: true);
        Assert.Equal((byte)0b0011, lobby.SettlingMask);

        int starts = 0;
        GameSession? StartSession(LobbyStartPlan plan)
        {
            starts++;
            return NetworkSessionFactory.Create(plan.ToSessionConfig(template: null), SessionTestSupport.Content, _tables.Catalog, seed: 42);
        }

        // 他人结算中，房主 Start 被拒，但自身结算位会被清除。
        Assert.Equal(LobbyCommandResult.Handled, lobby.HandleCommand(LobbyVerbs.Start, 0, StartSession, out GameSession? started));
        Assert.Null(started);
        Assert.Equal(0, starts);
        Assert.Equal((byte)0b0010, lobby.SettlingMask);

        // Ready(slot=3) 清除结算位。
        Assert.Equal(LobbyCommandResult.Handled, lobby.HandleCommand(LobbyVerbs.Ready, 1, StartSession, out _, LobbyVerbs.ReadySlotReturnToLobby));
        Assert.Equal((byte)0, lobby.SettlingMask);

        // 再次置结算中，Ready(slot=0) 与 Leave 同样自动清除结算位。
        lobby.ResetToWaiting(markSeatedAsSettling: true);
        Assert.True(lobby.SetReady(0, true));
        Assert.Equal((byte)0b0010, lobby.SettlingMask);
        Assert.True(lobby.Leave(1));
        Assert.Equal((byte)0, lobby.SettlingMask);

        // 无他人结算中时房主可正常开局。
        Assert.Equal(LobbyCommandResult.StartRequested, lobby.HandleCommand(LobbyVerbs.Start, 0, StartSession, out started));
        Assert.NotNull(started);
        Assert.Equal(1, starts);
        Assert.Equal((byte)0, lobby.SettlingMask);
    }

    private sealed class FastGameSessionFactory : ISessionHostFactory
    {
        public GameSession Create(
            SessionConfig config,
            Mahjong.Core.Content.ContentCatalog content,
            TableCatalog tables,
            ulong seed,
            Mahjong.Session.Sync.ISyncRecorder? recorder,
            string replayId) =>
            NetworkSessionFactory.Create(config with { TickRate = 1 }, content, tables, seed, recorder, replayId);
    }

    private TcpSessionHostOptions Options() =>
        NetworkTestKit.CreateOptions(SessionTestSupport.Content, _tables.Catalog);
}
