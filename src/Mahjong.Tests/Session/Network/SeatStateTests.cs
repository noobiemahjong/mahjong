using Mahjong.Core.Content.Tables;
using Mahjong.Core.Rules;
using Mahjong.Session;
using Mahjong.Tests.Content.Tables;
using Mahjong.Tests.Session.Support;
using Xunit;

namespace Mahjong.Tests.Session.Network;

/// <summary>
/// 座位扩展面：<see cref="SeatState"/> 取值、<see cref="GameSession.Seats"/> 初值、
/// <see cref="GameSession.GetSeatState"/> 越界，以及三条状态方法各自只改状态并产 <c>SeatStateChanged</c>。
/// </summary>
[Collection("table-catalog")]
public sealed class SeatStateTests
{
    private readonly TableCatalogFixture _fixture;

    public SeatStateTests(TableCatalogFixture fixture) => _fixture = fixture;

    private GameSession Create(SessionConfig config) =>
        SessionTestSupport.Create(config, _fixture.Catalog, seed: 42);

    [Fact]
    public void SeatState_HasFourValuesWithFixedNumbers()
    {
        SeatState[] values = Enum.GetValues<SeatState>();

        Assert.Equal(4, values.Length);
        Assert.Equal(
            new byte[]
            {
                (byte)SeatState.Online,
                (byte)SeatState.Grace,
                (byte)SeatState.Bot,
                (byte)SeatState.Offline,
            },
            values.Select(value => (byte)value).ToArray());
        Assert.Equal(0, (byte)SeatState.Online);
        Assert.Equal(1, (byte)SeatState.Grace);
        Assert.Equal(2, (byte)SeatState.Bot);
        Assert.Equal(3, (byte)SeatState.Offline);
    }

    [Fact]
    public void Seats_InitialStates_AreHumanOnlineAndOthersBot()
    {
        GameSession session = Create(new SessionConfig(0, 3));

        Assert.False(session.IsStarted);
        Assert.Empty(session.DrainEvents(255));
        Assert.Equal(GameState.PlayerCount, session.Seats.Count);
        for (byte seat = 0; seat < GameState.PlayerCount; seat++)
        {
            SeatStatus status = session.Seats[seat];
            Assert.Equal(seat, status.Seat);
            Assert.Equal(seat == 0 ? SeatState.Online : SeatState.Bot, status.State);
            Assert.Equal(seat != 0, status.BotDriven);
            Assert.Equal(0, status.GraceDeadlineTick);
            Assert.Equal(status.State, session.GetSeatState(seat));
        }

        GameSession multi = Create(new SessionConfig(null, 2, HumanSeats: new HashSet<byte> { 1, 3 }));
        Assert.Equal(
            new[] { SeatState.Bot, SeatState.Online, SeatState.Bot, SeatState.Online },
            multi.Seats.Select(status => status.State).ToArray());
    }

    [Fact]
    public void GetSeatState_RejectsSeatsOutsideZeroToThree()
    {
        GameSession session = Create(new SessionConfig(null, 4));

        ArgumentOutOfRangeException seat4 =
            Assert.Throws<ArgumentOutOfRangeException>(() => session.GetSeatState(4));
        ArgumentOutOfRangeException seat255 =
            Assert.Throws<ArgumentOutOfRangeException>(() => session.GetSeatState(255));
        Assert.Equal("seat", seat4.ParamName);
        Assert.Equal("seat", seat255.ParamName);
    }

    [Fact]
    public void SetSeatOffline_EmitsGraceAndFreezesDeadlineOnRepeatedCall()
    {
        GameSession session = Create(new SessionConfig(0, 3));
        session.Start();
        session.Step(1);
        session.DrainEvents(255);

        session.SetSeatOffline(0, 300);

        Assert.Equal(SeatState.Grace, session.GetSeatState(0));
        Assert.Equal(session.Tick + 300, session.Seats[0].GraceDeadlineTick);
        SessionEvent changed = Assert.Single(session.DrainEvents(255));
        Assert.Equal(SessionEventKind.SeatStateChanged, changed.Kind);
        Assert.Equal((byte)1, SessionEventPayloadReader.ReadSeatStateChanged(changed).State);

        // 自环：不延长 deadline、不重复 emit。
        session.SetSeatOffline(0, 5);
        Assert.Equal(session.Tick + 300, session.Seats[0].GraceDeadlineTick);
        Assert.Empty(session.DrainEvents(255));

        Assert.Throws<ArgumentOutOfRangeException>(() => session.SetSeatOffline(0, 0));
    }

    [Fact]
    public void TakeoverByBot_EmitsBotStateAndMarksBotDriven()
    {
        GameSession session = Create(new SessionConfig(0, 3));
        session.Start();
        session.SetSeatOffline(0, 10);
        session.DrainEvents(255);

        session.TakeoverByBot(0);

        Assert.Equal(SeatState.Bot, session.GetSeatState(0));
        Assert.True(session.Seats[0].BotDriven);
        Assert.Equal(0, session.Seats[0].GraceDeadlineTick);
        SessionEvent changed = Assert.Single(session.DrainEvents(255));
        Assert.Equal((byte)2, SessionEventPayloadReader.ReadSeatStateChanged(changed).State);

        // 已在 Bot 时重复调用是自环，不产事件。
        session.TakeoverByBot(0);
        Assert.Empty(session.DrainEvents(255));
    }

    [Fact]
    public void ResumeSeat_EmitsOnlineState_AndBeginReconnectKeepsStateSilent()
    {
        GameSession session = Create(new SessionConfig(0, 3));
        session.Start();
        session.SetSeatOffline(0, 10);
        session.TakeoverByBot(0);
        session.DrainEvents(255);

        // BeginReconnect 只置挂起子态：不改 SeatState、不产事件。
        session.BeginReconnect(0);
        Assert.Equal(SeatState.Bot, session.GetSeatState(0));
        Assert.Empty(session.DrainEvents(255));

        session.ResumeSeat(0);

        Assert.Equal(SeatState.Online, session.GetSeatState(0));
        Assert.False(session.Seats[0].BotDriven);
        Assert.Equal(0, session.Seats[0].GraceDeadlineTick);
        SessionEvent changed = Assert.Single(session.DrainEvents(255));
        Assert.Equal((byte)0, SessionEventPayloadReader.ReadSeatStateChanged(changed).State);

        // 已在 Online 时重复调用是自环，不产事件。
        session.ResumeSeat(0);
        Assert.Empty(session.DrainEvents(255));
    }
}
