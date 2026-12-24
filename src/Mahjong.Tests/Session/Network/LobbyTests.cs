using Mahjong.Core.Content.Tables;
using Mahjong.Core.Flow;
using Mahjong.Core.Protocol;
using Mahjong.Session;
using Mahjong.Session.Network;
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
    public void Snapshot_HasFiveFieldsAndStartsWaiting()
    {
        LobbyStatePayload payload = LobbyStatePayload.Empty;

        Assert.Equal(LobbyStates.Waiting, payload.State);
        Assert.Equal((byte)0, payload.Players);
        Assert.Equal(LobbyStatePayload.SeatCount, payload.MaxPlayers);
        Assert.Equal((byte)0, payload.ReadyMask);
        Assert.Equal(LobbyStatePayload.NoHost, payload.HostSeat);

        byte[] body = new byte[LobbyStatePayload.PayloadBytes];
        payload.WriteTo(body);
        Assert.Equal(new byte[] { LobbyStates.Waiting, 0, LobbyStatePayload.SeatCount, 0, LobbyStatePayload.NoHost }, body);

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

    private TcpSessionHostOptions Options() =>
        NetworkTestKit.CreateOptions(SessionTestSupport.Content, _tables.Catalog);
}
