using Mahjong.Core.Content.Tables;
using Mahjong.Session;
using Mahjong.Tests.Content.Tables;
using Mahjong.Tests.Session.Support;
using Xunit;

namespace Mahjong.Tests.Session;

/// <summary>
/// 多真人配置：<see cref="SessionConfig.HumanSeats"/> 的推导与冲突、<see cref="SessionConfig.BotCount"/> 配对、
/// 尾部参数 <see cref="SessionConfig.GraceTicks"/>，以及 <see cref="LocalSessionFactory"/> 两个既有入口的座位语义不变。
/// </summary>
[Collection("table-catalog")]
public sealed class SessionConfigMultiHumanTests
{
    private readonly TableCatalogFixture _fixture;

    public SessionConfigMultiHumanTests(TableCatalogFixture fixture) => _fixture = fixture;

    private GameSession Create(SessionConfig config) =>
        SessionTestSupport.Create(config, _fixture.Catalog, seed: 42);

    [Fact]
    public void HumanSeatsNull_DerivesHumanSetFromHumanSeat()
    {
        Assert.Equal(
            new[] { SeatState.Online, SeatState.Bot, SeatState.Bot, SeatState.Bot },
            Create(new SessionConfig(0, 3)).Seats.Select(status => status.State).ToArray());
        Assert.Equal(
            new[] { SeatState.Bot, SeatState.Bot, SeatState.Online, SeatState.Bot },
            Create(new SessionConfig(2, 3)).Seats.Select(status => status.State).ToArray());
        Assert.Equal(
            new[] { SeatState.Bot, SeatState.Bot, SeatState.Bot, SeatState.Bot },
            Create(new SessionConfig(null, 4)).Seats.Select(status => status.State).ToArray());
    }

    [Fact]
    public void HumanSeatsExplicit_MarksEveryListedSeatOnline()
    {
        GameSession session = Create(new SessionConfig(null, 2, HumanSeats: new HashSet<byte> { 0, 2 }));

        Assert.Equal(
            new[] { SeatState.Online, SeatState.Bot, SeatState.Online, SeatState.Bot },
            session.Seats.Select(status => status.State).ToArray());
        Assert.False(session.Seats[0].BotDriven);
        Assert.True(session.Seats[1].BotDriven);
        Assert.False(session.Seats[2].BotDriven);
        Assert.True(session.Seats[3].BotDriven);
        Assert.Equal(SeatState.Online, session.GetSeatState(2));
    }

    [Fact]
    public void HumanSeatsAllFour_WithZeroBots_ConstructsFourHumanSession()
    {
        GameSession session = Create(new SessionConfig(
            null,
            0,
            HumanSeats: new HashSet<byte> { 0, 1, 2, 3 }));

        Assert.All(session.Seats, status => Assert.Equal(SeatState.Online, status.State));
        Assert.All(session.Seats, status => Assert.False(status.BotDriven));
    }

    [Fact]
    public void HumanSeatsConflictingWithHumanSeat_ThrowsArgumentException()
    {
        ArgumentException mixed = Assert.Throws<ArgumentException>(
            () => Create(new SessionConfig(0, 3, HumanSeats: new HashSet<byte> { 0, 1 })));
        Assert.Equal("config", mixed.ParamName);

        ArgumentException disjoint = Assert.Throws<ArgumentException>(
            () => Create(new SessionConfig(0, 3, HumanSeats: new HashSet<byte> { 1 })));
        Assert.Equal("config", disjoint.ParamName);

        ArgumentException empty = Assert.Throws<ArgumentException>(
            () => Create(new SessionConfig(0, 3, HumanSeats: new HashSet<byte>())));
        Assert.Equal("config", empty.ParamName);

        // 集合恰为 { HumanSeat } 不算冲突。
        Assert.Equal(
            new[] { SeatState.Online, SeatState.Bot, SeatState.Bot, SeatState.Bot },
            Create(new SessionConfig(0, 3, HumanSeats: new HashSet<byte> { 0 }))
                .Seats.Select(status => status.State).ToArray());
    }

    [Fact]
    public void HumanSeatsOutsideZeroToThree_ThrowsOutOfRange()
    {
        ArgumentOutOfRangeException single = Assert.Throws<ArgumentOutOfRangeException>(
            () => Create(new SessionConfig(null, 3, HumanSeats: new HashSet<byte> { 4 })));
        Assert.Equal("config", single.ParamName);

        ArgumentOutOfRangeException mixed = Assert.Throws<ArgumentOutOfRangeException>(
            () => Create(new SessionConfig(null, 2, HumanSeats: new HashSet<byte> { 0, 7 })));
        Assert.Equal("config", mixed.ParamName);
    }

    [Fact]
    public void BotCount_MustEqualFourMinusHumanSeats()
    {
        ArgumentException tooMany = Assert.Throws<ArgumentException>(
            () => Create(new SessionConfig(null, 3, HumanSeats: new HashSet<byte> { 0, 1 })));
        Assert.Equal("config", tooMany.ParamName);

        ArgumentException tooFew = Assert.Throws<ArgumentException>(
            () => Create(new SessionConfig(null, 1, HumanSeats: new HashSet<byte> { 0, 1 })));
        Assert.Equal("config", tooFew.ParamName);

        // 单真人组合的既有口径不变：BotCount 必须为 3，四 Bot 必须为 4。
        Assert.Throws<ArgumentException>(() => Create(new SessionConfig(0, 4)));
        Assert.Throws<ArgumentException>(() => Create(new SessionConfig(null, 3)));
    }

    [Fact]
    public void GraceTicks_DefaultsTo300_AndFactoryEntriesKeepSeatSemantics()
    {
        Assert.Equal(300, new SessionConfig(null, 4).GraceTicks);
        Assert.Equal(300, new SessionConfig(0, 3).GraceTicks);
        Assert.Equal(120, new SessionConfig(0, 3, GraceTicks: 120).GraceTicks);

        GameSession single = LocalSessionFactory.CreateSinglePlayer(
            SessionTestSupport.Content,
            _fixture.Catalog,
            seed: 42);
        Assert.Equal(
            new[] { SeatState.Online, SeatState.Bot, SeatState.Bot, SeatState.Bot },
            single.Seats.Select(status => status.State).ToArray());

        GameSession bots = LocalSessionFactory.CreateFourBots(
            SessionTestSupport.Content,
            _fixture.Catalog,
            seed: 42);
        Assert.All(bots.Seats, status => Assert.Equal(SeatState.Bot, status.State));

        // 多真人配置同样经 LocalSessionFactory.Create 装配，工厂签名不变。
        GameSession multi = LocalSessionFactory.Create(
            new SessionConfig(null, 2, HumanSeats: new HashSet<byte> { 1, 2 }),
            SessionTestSupport.Content,
            _fixture.Catalog,
            seed: 42);
        Assert.Equal(
            new[] { SeatState.Bot, SeatState.Online, SeatState.Online, SeatState.Bot },
            multi.Seats.Select(status => status.State).ToArray());
    }
}
