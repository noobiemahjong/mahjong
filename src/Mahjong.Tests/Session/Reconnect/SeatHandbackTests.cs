using Mahjong.Core.Flow;
using Mahjong.Session;
using Mahjong.Tests.Content.Tables;
using Mahjong.Tests.Session.Support;
using Xunit;

namespace Mahjong.Tests.Session.Reconnect;

/// <summary>
/// 托管交还（T-3 §3/C5）：60s（600 tick）后 <c>ResumeSeat</c> 立即交还，
/// 撤掉未到期 Bot 提交、不换 <c>requestId</c>、按语境重置超时为完整时长并同 <c>requestId</c> 重发 <c>RequestOpened</c>。
/// </summary>
[Collection("table-catalog")]
public sealed class SeatHandbackTests
{
    private readonly TableCatalogFixture _fixture;

    public SeatHandbackTests(TableCatalogFixture fixture) => _fixture = fixture;

    [Fact]
    public void ResumeSeatAfter60s_CancelsPendingBotSubmissionAndResetsDeadlineWithSameRequestId()
    {
        const int turnTimeout = 600;
        const int graceTicks = 300;
        SessionConfig config = new(
            HumanSeat: 0,
            BotCount: 3,
            TickRate: 10,
            TurnTimeoutTicks: turnTimeout,
            ResponseTimeoutTicks: 150,
            GraceTicks: graceTicks);
        GameSession session = SessionTestSupport.Create(config, _fixture.Catalog, seed: 77);
        session.Start();

        long tick = 0;
        while (tick < 200 && !session.ActiveRequests.Any(r => r.Seat == 0))
        {
            tick++;
            session.Step(tick);
        }

        Assert.True(session.ActiveRequests.Any(r => r.Seat == 0), "应能推进到座位 0 有开放请求。");

        // 断线进宽限 → 300 tick 后 Bot 接管 → 推进到 600 tick（60s）并等待座位 0 出现新请求
        session.SetSeatOffline(0, graceTicks);
        long targetTick = tick + 600;
        while (tick < targetTick && !session.IsGameOver)
        {
            tick++;
            session.Step(tick);
        }

        Assert.Equal(SeatState.Bot, session.GetSeatState(0));

        // 推进到座位 0 刚打开一个新请求（BotSubmission 延迟 3 tick，尚未到期）
        while (!session.IsGameOver && !session.ActiveRequests.Any(r => r.Seat == 0))
        {
            tick++;
            session.Step(tick);
        }

        Assert.False(session.IsGameOver);
        PendingRequest before = session.ActiveRequests.First(r => r.Seat == 0);
        session.DrainEvents(255);

        // 立即交还：撤未到期 BotSubmission、重置 deadline、同 requestId 重发 RequestOpened
        session.ResumeSeat(0);
        Assert.Equal(SeatState.Online, session.GetSeatState(0));
        Assert.False(session.Seats[0].BotDriven);

        PendingRequest after = Assert.Single(session.ActiveRequests, r => r.RequestId == before.RequestId);
        long expectedDeadline = before.Kind is RequestKind.Discard or RequestKind.Win
            ? session.Tick + turnTimeout
            : session.Tick + config.ResponseTimeoutTicks;
        Assert.Equal(expectedDeadline, after.DeadlineTick);

        IReadOnlyList<SessionEvent> events = session.DrainEvents(255);
        SessionEvent reopened = Assert.Single(events, e => e.Kind == SessionEventKind.RequestOpened);
        RequestOpenedPayload reopenedPayload = SessionEventPayloadReader.ReadRequestOpened(reopened);
        Assert.Equal(before.RequestId, reopenedPayload.RequestId);
        Assert.Equal(expectedDeadline, reopenedPayload.DeadlineTick);

        // 推进 5 tick（超过 Bot 3 tick 延迟）：未到期 BotSubmission 已被撤，请求仍开放等待真人操作
        for (int i = 0; i < 5; i++)
        {
            tick++;
            session.Step(tick);
        }

        Assert.Contains(session.ActiveRequests, r => r.RequestId == before.RequestId);
    }
}
