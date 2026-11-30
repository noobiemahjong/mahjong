using Mahjong.Session;
using Mahjong.Tests.Content.Tables;
using Mahjong.Tests.Session.Support;
using Xunit;

namespace Mahjong.Tests.Session.Reconnect;

/// <summary>
/// 宽限到期与 Bot 接管（T-3 §3/C2/C3）：300 tick（10Hz = 30s）边界精确判定，
/// 第 299 tick 不接管、第 300 tick 当 tick 接管；重复 <c>SetSeatOffline</c> 不延长 deadline。
/// </summary>
[Collection("table-catalog")]
public sealed class GraceTakeoverTests
{
    private readonly TableCatalogFixture _fixture;

    public GraceTakeoverTests(TableCatalogFixture fixture) => _fixture = fixture;

    [Fact]
    public void SetSeatOffline300_DoesNotTakeoverAt299_AndTakesOverAt300()
    {
        SessionConfig config = new(HumanSeat: 0, BotCount: 3, TickRate: 10, TurnTimeoutTicks: 600, ResponseTimeoutTicks: 150, GraceTicks: 300);
        Assert.Equal(300, config.GraceTicks);

        GameSession session = SessionTestSupport.Create(config, _fixture.Catalog, seed: 42);
        session.Start();
        session.Step(1);
        session.DrainEvents(255);

        session.SetSeatOffline(0, config.GraceTicks);
        Assert.Equal(SeatState.Grace, session.GetSeatState(0));
        Assert.Equal(301, session.Seats[0].GraceDeadlineTick);

        for (long tick = 2; tick <= 300; tick++)
        {
            session.Step(tick);
        }

        Assert.Equal(SeatState.Grace, session.GetSeatState(0));
        Assert.False(session.Seats[0].BotDriven);

        // 第 301 tick（tick == graceDeadlineTick）当 tick 接管
        session.Step(301);
        Assert.Equal(SeatState.Bot, session.GetSeatState(0));
        Assert.True(session.Seats[0].BotDriven);
        Assert.Equal(0, session.Seats[0].GraceDeadlineTick);
    }

    [Fact]
    public void RepeatedSetSeatOffline_DoesNotExtendGraceDeadline()
    {
        GameSession session = SessionTestSupport.Create(new SessionConfig(0, 3), _fixture.Catalog, seed: 43);
        session.Start();
        session.Step(1);

        session.SetSeatOffline(0, 10);
        Assert.Equal(11, session.Seats[0].GraceDeadlineTick);

        for (long tick = 2; tick <= 8; tick++)
        {
            session.Step(tick);
        }

        // 途中重复调用 SetSeatOffline 不延长 deadline
        session.SetSeatOffline(0, 300);
        Assert.Equal(11, session.Seats[0].GraceDeadlineTick);

        session.Step(9);
        session.Step(10);
        Assert.Equal(SeatState.Grace, session.GetSeatState(0));

        session.Step(11);
        Assert.Equal(SeatState.Bot, session.GetSeatState(0));
    }

    [Fact]
    public void InvalidGraceTicks_IsRejectedByConfigValidation()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() =>
            SessionTestSupport.Create(new SessionConfig(0, 3, GraceTicks: 0), _fixture.Catalog, seed: 1));
    }
}
