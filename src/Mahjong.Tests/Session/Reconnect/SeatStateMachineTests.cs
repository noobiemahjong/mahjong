using Mahjong.Core.Flow;
using Mahjong.Core.Protocol;
using Mahjong.Core.Rules;
using Mahjong.Session;
using Mahjong.Session.Stream;
using Mahjong.Tests.Content.Tables;
using Mahjong.Tests.Session.Support;
using Xunit;

namespace Mahjong.Tests.Session.Reconnect;

/// <summary>
/// 座位状态机（T-3 §1/C1/C2）：转移表逐行可驱动、非法转移无副作用（自环不产事件）、
/// <c>SeatStateChanged</c> 与 <c>Sync kind 2</c> 同值域 0–3、终态 <c>Offline</c> 不可恢复。
/// </summary>
[Collection("table-catalog")]
public sealed class SeatStateMachineTests
{
    private readonly TableCatalogFixture _fixture;

    public SeatStateMachineTests(TableCatalogFixture fixture) => _fixture = fixture;

    private GameSession CreateStarted(SessionConfig config, ulong seed = 101)
    {
        GameSession session = SessionTestSupport.Create(config, _fixture.Catalog, seed);
        session.Start();
        session.DrainEvents(255);
        return session;
    }

    [Fact]
    public void TransitionTable_AllRowsDriveExpectedStatesAndEvents()
    {
        GameSession session = CreateStarted(new SessionConfig(0, 3));
        session.Step(1);
        session.DrainEvents(255);

        // 1. Online -> Grace
        session.SetSeatOffline(0, 300);
        Assert.Equal(SeatState.Grace, session.GetSeatState(0));
        Assert.Equal(301, session.Seats[0].GraceDeadlineTick);
        AssertSingleSeatStateEvent(session, 0, (byte)SeatState.Grace);

        // 5. Grace 重复 SetSeatOffline -> 自环，不延长 deadline、不重复 emit
        session.SetSeatOffline(0, 50);
        Assert.Equal(SeatState.Grace, session.GetSeatState(0));
        Assert.Equal(301, session.Seats[0].GraceDeadlineTick);
        Assert.Empty(session.DrainEvents(255));

        // 6. Grace(ReconnectPending) 中断 -> 还原 Grace 与原 deadline，无事件
        session.BeginReconnect(0);
        Assert.True(session.IsReconnectPending(0));
        Assert.Empty(session.DrainEvents(255));
        session.CancelReconnect(0);
        Assert.False(session.IsReconnectPending(0));
        Assert.Equal(SeatState.Grace, session.GetSeatState(0));
        Assert.Equal(301, session.Seats[0].GraceDeadlineTick);
        Assert.Empty(session.DrainEvents(255));

        // 2. Grace -> Online
        session.ResumeSeat(0);
        Assert.Equal(SeatState.Online, session.GetSeatState(0));
        Assert.Equal(0, session.Seats[0].GraceDeadlineTick);
        Assert.Contains(
            session.DrainEvents(255),
            e => e.Kind == SessionEventKind.SeatStateChanged
                && SessionEventPayloadReader.ReadSeatStateChanged(e) == new SeatStateChangedPayload(0, (byte)SeatState.Online));

        // 3. Grace -> Bot
        session.SetSeatOffline(0, 5);
        session.DrainEvents(255);
        session.TakeoverByBot(0);
        Assert.Equal(SeatState.Bot, session.GetSeatState(0));
        Assert.True(session.Seats[0].BotDriven);
        AssertSingleSeatStateEvent(session, 0, (byte)SeatState.Bot);

        // 5b. Bot 重复 SetSeatOffline -> 自环无事件
        session.SetSeatOffline(0, 100);
        Assert.Equal(SeatState.Bot, session.GetSeatState(0));
        Assert.Empty(session.DrainEvents(255));

        // 4. Bot -> Online
        session.ResumeSeat(0);
        Assert.Equal(SeatState.Online, session.GetSeatState(0));
        Assert.False(session.Seats[0].BotDriven);
        Assert.Contains(
            session.DrainEvents(255),
            e => e.Kind == SessionEventKind.SeatStateChanged
                && SessionEventPayloadReader.ReadSeatStateChanged(e) == new SeatStateChangedPayload(0, (byte)SeatState.Online));

        // 7. Online -> Offline（终态）
        session.MarkSeatTerminalOffline(0);
        Assert.Equal(SeatState.Offline, session.GetSeatState(0));
        AssertSingleSeatStateEvent(session, 0, (byte)SeatState.Offline);

        // 8. Offline 不可恢复，重复调用无副作用不产事件
        session.BeginReconnect(0);
        session.ResumeSeat(0);
        session.SetSeatOffline(0, 10);
        session.TakeoverByBot(0);
        session.MarkSeatTerminalOffline(0);
        Assert.Equal(SeatState.Offline, session.GetSeatState(0));
        Assert.Empty(session.DrainEvents(255));
    }

    [Fact]
    public void IllegalTransitions_HaveNoSideEffects()
    {
        GameSession session = CreateStarted(new SessionConfig(0, 3));

        // Online -> TakeoverByBot 非法（只能 Grace -> Bot，CR-M2T2-21）
        session.TakeoverByBot(0);
        Assert.Equal(SeatState.Online, session.GetSeatState(0));
        Assert.False(session.Seats[0].BotDriven);
        Assert.Empty(session.DrainEvents(255));

        // Online -> ResumeSeat 自环无副作用
        session.ResumeSeat(0);
        Assert.Equal(SeatState.Online, session.GetSeatState(0));
        Assert.Empty(session.DrainEvents(255));
    }

    [Fact]
    public void SeatStateChangedAndSyncKind2_ShareExactValueDomainZeroToThree()
    {
        Span<byte> frame = stackalloc byte[FrameCodec.HeaderBytes + SyncEncoder.KindBytes + 2];
        Span<byte> body = stackalloc byte[2];
        foreach (SeatState state in Enum.GetValues<SeatState>())
        {
            byte raw = (byte)state;
            Assert.InRange(raw, (byte)0, (byte)3);
            body[0] = 2;
            body[1] = raw;
            int written = SyncEncoder.Write(frame, SyncKinds.SeatState, body);
            Assert.True(FrameCodec.TryReadFrame(frame[..written], out byte type, out ReadOnlySpan<byte> payload));
            Assert.Equal(FrameTypes.Sync, type);
            Assert.Equal(SyncKinds.SeatState, payload[0]);
            Assert.Equal((byte)2, payload[1]);
            Assert.Equal(raw, payload[2]);
        }
    }

    [Fact]
    public void GameEnded_TransitionsAllSeatsToOfflineOnceAndNeverReEmits()
    {
        GameSession session = SessionTestSupport.CreateFourBots(_fixture.Catalog, seed: 19);
        session.Start();
        long tick = 0;
        while (!session.IsGameOver && tick < 20_000)
        {
            tick++;
            session.Step(tick);
        }

        Assert.True(session.IsGameOver);
        for (byte seat = 0; seat < GameState.PlayerCount; seat++)
        {
            Assert.Equal(SeatState.Offline, session.GetSeatState(seat));
        }

        IReadOnlyList<SessionEvent> all = session.DrainEvents(255);
        int offlineCount = all.Count(e =>
            e.Kind == SessionEventKind.SeatStateChanged
            && SessionEventPayloadReader.ReadSeatStateChanged(e).State == (byte)SeatState.Offline);
        Assert.Equal(GameState.PlayerCount, offlineCount);

        // 终局后再 Step 不重复 emit
        session.Step(tick + 1);
        Assert.Empty(session.DrainEvents(255));
    }

    private static void AssertSingleSeatStateEvent(GameSession session, byte seat, byte expectedState)
    {
        SessionEvent ev = Assert.Single(session.DrainEvents(255));
        Assert.Equal(SessionEventKind.SeatStateChanged, ev.Kind);
        SeatStateChangedPayload payload = SessionEventPayloadReader.ReadSeatStateChanged(ev);
        Assert.Equal(seat, payload.Seat);
        Assert.Equal(expectedState, payload.State);
    }
}
