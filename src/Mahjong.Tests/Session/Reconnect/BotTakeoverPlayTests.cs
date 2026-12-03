using Mahjong.Core.Flow;
using Mahjong.Core.Rules;
using Mahjong.Session;
using Mahjong.Session.Network;
using Mahjong.Session.Sync;
using Mahjong.Tests.Content.Tables;
using Mahjong.Tests.Session.Support;
using Xunit;

namespace Mahjong.Tests.Session.Reconnect;

/// <summary>
/// Bot 托管对局（D5/D6）：托管期 Bot 应答合法并能打完 8 局；
/// 托管不改计分/座位/牌权；托管期该座人类入站命令由宿主适配器丢弃。
/// </summary>
[Collection("table-catalog")]
public sealed class BotTakeoverPlayTests
{
    private readonly TableCatalogFixture _fixture;

    public BotTakeoverPlayTests(TableCatalogFixture fixture) => _fixture = fixture;

    [Fact]
    public void BotTakeover_PlaysLegallyToGameOver_AndAdapterDropsHumanCommands()
    {
        SessionConfig config = new(HumanSeat: 0, BotCount: 3, TickRate: 10, GraceTicks: 5);
        IsomorphicGameSession session = NetworkSessionFactory.Create(config, SessionTestSupport.Content, _fixture.Catalog, seed: 303);
        session.Start();

        SeatDirectory seats = new();
        SpectatorDirectory spectators = new(8);
        byte[] token = new byte[32];
        token[0] = 1;
        seats.TryBind(0, 1, token, out _);
        NetworkSessionAdapter adapter = new(session, seats, spectators, () => 2);

        long tick = 0;
        while (tick < 200 && (session.ActiveDecision is not { Kind: DecisionKind.TurnAction } || session.State.CurrentSeat != 0))
        {
            tick++;
            session.Step(tick);
        }

        Assert.NotNull(session.ActiveDecision);
        string hashBeforeDisconnect = StateHash.Compute(session.State);
        session.SetSeatOffline(0, 5);
        Assert.Equal(hashBeforeDisconnect, StateHash.Compute(session.State));

        for (int i = 0; i < 5; i++)
        {
            tick++;
            session.Step(tick);
        }

        Assert.Equal(SeatState.Bot, session.GetSeatState(0));
        Assert.Equal(hashBeforeDisconnect, StateHash.Compute(session.State));

        // 托管期人类提交由宿主适配器丢弃
        DecisionContext active = session.ActiveDecision!.Value;
        SubmitResult dropped = adapter.Submit(new GameCommand(1, tick, 0, CommandVerb.Discard, 0, 0, active.DecisionId));
        Assert.False(dropped.Accepted);
        Assert.Equal("seat-bot-taken-over", dropped.Reason);

        // 托管 Bot 正常驱动整场 8 局完局
        while (!session.IsGameOver && tick < 20_000)
        {
            tick++;
            session.Step(tick);
        }

        Assert.True(session.IsGameOver);
        Assert.NotEqual(hashBeforeDisconnect, StateHash.Compute(session.State));
    }
}
