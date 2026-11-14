using Mahjong.Core.Content.Tables;
using Mahjong.Core.Flow;
using Mahjong.Core.Rules;
using Mahjong.Session;
using Mahjong.Tests.Content.Tables;
using Mahjong.Tests.Session.Support;
using Xunit;

namespace Mahjong.Tests.Session.Requests;

/// <summary>
/// 响应窗口 Allowed 收窄：RequestOpened 发出的载荷按校验器对请求座复核碰/杠，
/// 只能碰时载荷不带 Kong 位；登记表里的 PendingRequest.Allowed 与 SubmitCore 的拒绝判据、
/// 拒绝文案保持原语义（拒绝仍是「当前局面不允许明杠」，不是「请求不允许该动词」）。
/// </summary>
[Collection("table-catalog")]
public sealed class AllowedNarrowingTests
{
    private static readonly AllowedVerbs WindowAllowed =
        AllowedVerbs.Pong | AllowedVerbs.Kong | AllowedVerbs.Pass;

    private const string KongRejectedReason = "当前局面不允许明杠。";

    private readonly TableCatalogFixture _fixture;

    public AllowedNarrowingTests(TableCatalogFixture fixture) => _fixture = fixture;

    [Fact]
    public void PongOnlyResponder_HasNoKongInRequestOpenedPayload()
    {
        Window window = Arrange(seed: 20261114, copies: 2);

        Assert.Equal(AllowedVerbs.Pong | AllowedVerbs.Pass, window.Payload.Allowed);
        Assert.True(window.Payload.Allowed.HasFlag(AllowedVerbs.Pong));
        Assert.True(window.Payload.Allowed.HasFlag(AllowedVerbs.Pass));
        Assert.False(window.Payload.Allowed.HasFlag(AllowedVerbs.Kong));
    }

    [Fact]
    public void KongCapableResponder_KeepsKongInRequestOpenedPayload()
    {
        Window window = Arrange(seed: 20261114, copies: 3);

        Assert.Equal(WindowAllowed, window.Payload.Allowed);
        Assert.True(window.Payload.Allowed.HasFlag(AllowedVerbs.Pong));
        Assert.True(window.Payload.Allowed.HasFlag(AllowedVerbs.Kong));
        Assert.True(window.Payload.Allowed.HasFlag(AllowedVerbs.Pass));
    }

    [Fact]
    public void KongSubmission_IsStillRejected_WithUnchangedReason()
    {
        Window window = Arrange(seed: 20261114, copies: 2);

        // 载荷收窄后登记表仍保留 Kong 位：拒绝来自动作复核，而不是「请求不允许该动词」。
        Assert.True(window.RegistryRequest.Allowed.HasFlag(AllowedVerbs.Kong));
        SubmitResult result = window.Session.Submit(
            SessionTestSupport.Command(window.Responder, CommandVerb.Kong, window.Payload.RequestId));

        Assert.False(result.Accepted);
        Assert.Equal(KongRejectedReason, result.Reason);
        Assert.Equal(0L, result.RequestId);
    }

    [Fact]
    public void NonResponderSeat_ReceivesNoRequestOpenedFrame()
    {
        Window window = Arrange(seed: 20261114, copies: 2);

        IReadOnlyList<SessionEvent> nonResponder = window.Session.DrainEvents(window.NonResponder);
        Assert.DoesNotContain(nonResponder, sessionEvent => sessionEvent.Kind == SessionEventKind.RequestOpened);

        // 目标座的流仍收到该请求，且载荷与全景流一致（同一次收窄结果）。
        RequestOpenedPayload own = SessionEventPayloadReader.ReadRequestOpened(
            Assert.Single(
                window.Session.DrainEvents(window.Responder),
                sessionEvent => sessionEvent.Kind == SessionEventKind.RequestOpened));
        Assert.Equal(window.Payload.RequestId, own.RequestId);
        Assert.Equal(window.Payload.Allowed, own.Allowed);
    }

    [Fact]
    public void Narrowing_OnlyRemovesBits_AndNeverWidensInsideWindow()
    {
        foreach (int copies in new[] { 2, 3 })
        {
            Window window = Arrange(seed: 20261114, copies: copies);

            // 登记表语义不变：窗口请求仍是 碰|杠|过。
            Assert.Equal(WindowAllowed, window.RegistryRequest.Allowed);
            // 载荷只做位清除：不存在登记表之外的位（不放宽）。
            Assert.Equal(AllowedVerbs.None, window.Payload.Allowed & ~window.RegistryRequest.Allowed);

            AllowedVerbs expected = copies == 3
                ? WindowAllowed
                : WindowAllowed & ~AllowedVerbs.Kong;
            Assert.Equal(expected, window.Payload.Allowed);
        }
    }

    /// <summary>
    /// 摆出一次弃牌响应窗口：庄家打出可响应牌，响应者手牌只放 <paramref name="copies"/> 张同牌种，
    /// 运行到窗口打开后返回视图（全景流载荷 + 登记表请求快照）。
    /// </summary>
    private Window Arrange(ulong seed, int copies)
    {
        GameSession session = SessionTestSupport.Create(
            new SessionConfig(null, 0, HumanSeats: new HashSet<byte> { 0, 1, 2, 3 }),
            _fixture.Catalog,
            seed);
        session.Start();
        session.Step(1);

        IReadOnlyList<SessionEvent> opening = session.DrainEvents(SessionTestSupport.FullViewSeat);
        RoundStartedPayload round = SessionEventPayloadReader.ReadRoundStarted(
            Assert.Single(opening, sessionEvent => sessionEvent.Kind == SessionEventKind.RoundStarted));
        RequestOpenedPayload discard = SessionEventPayloadReader.ReadRequestOpened(
            Assert.Single(opening, sessionEvent => sessionEvent.Kind == SessionEventKind.RequestOpened));
        Assert.Equal(RequestKind.Discard, discard.Kind);
        Assert.Equal(round.BankerSeat, discard.Seat);

        byte banker = round.BankerSeat;
        byte responder = (byte)((banker + 1) % GameState.PlayerCount);
        byte nonResponder = (byte)((responder + 1) % GameState.PlayerCount);
        if (nonResponder == banker)
        {
            nonResponder = (byte)((nonResponder + 1) % GameState.PlayerCount);
        }

        (Tile target, int handSlot) = PlantResponderHand(session.State, banker, responder, copies);

        SubmitResult submitted = session.Submit(
            SessionTestSupport.Command(banker, CommandVerb.Discard, discard.RequestId, handSlot, target.Id));
        Assert.True(submitted.Accepted, submitted.Reason);

        session.Step(2);
        IReadOnlyList<SessionEvent> windowEvents = session.DrainEvents(SessionTestSupport.FullViewSeat);
        RequestOpenedPayload payload = SessionEventPayloadReader.ReadRequestOpened(
            Assert.Single(windowEvents, sessionEvent => sessionEvent.Kind == SessionEventKind.RequestOpened));
        Assert.Equal(responder, payload.Seat);
        Assert.Equal(RequestKind.Pong, payload.Kind);

        PendingRequest registryRequest = Assert.Single(
            session.ActiveRequests,
            request => request.RequestId == payload.RequestId);
        return new Window(session, responder, nonResponder, payload, registryRequest);
    }

    /// <summary>
    /// 选一张庄家手牌作被响应弃牌，并把 <paramref name="copies"/> 张同牌种物理牌放进响应者手牌（手牌保持 13 张）。
    /// 该牌种在庄家手里必须恰有 1 张、且在响应者手牌与牌墙里凑得齐，避免其他座位成为候选。
    /// </summary>
    private static (Tile Target, int HandSlot) PlantResponderHand(
        GameState state,
        byte banker,
        byte responder,
        int copies)
    {
        PlayerState bankerPlayer = state.Players[banker];
        PlayerState responderPlayer = state.Players[responder];
        TileZone wall = state.Wall;
        TileType joker = SessionTestSupport.Joker;
        bool jokerActive = (byte)joker.Suit >= (byte)SuitType.Character
            && (byte)joker.Suit <= (byte)SuitType.Dragon;

        foreach (Tile candidate in bankerPlayer.Hand.Items)
        {
            ushort typeId = candidate.Type.Id;
            if (jokerActive && typeId == joker.Id)
            {
                continue;
            }

            if (bankerPlayer.Hand.Items.Count(tile => tile.Type.Id == typeId) != 1)
            {
                continue;
            }

            int available = responderPlayer.Hand.Items.Count(tile => tile.Type.Id == typeId)
                + wall.Items.Count(tile => tile.Type.Id == typeId);
            if (available < copies)
            {
                continue;
            }

            List<Tile> pool = [];
            for (int slot = responderPlayer.Hand.Count - 1; slot >= 0; slot--)
            {
                if (responderPlayer.Hand[slot].Type.Id == typeId)
                {
                    pool.Add(responderPlayer.Hand.RemoveAt(slot));
                }
            }

            List<Tile> spare = [];
            while (responderPlayer.Hand.Count + copies > 13)
            {
                spare.Add(responderPlayer.Hand.RemoveAt(responderPlayer.Hand.Count - 1));
            }

            for (int slot = wall.Count - 1; slot >= 0 && pool.Count < copies; slot--)
            {
                if (wall[slot].Type.Id == typeId)
                {
                    pool.Add(wall.RemoveAt(slot));
                }
            }

            for (int index = 0; index < copies; index++)
            {
                responderPlayer.Hand.Append(pool[index]);
            }

            for (int index = copies; index < pool.Count; index++)
            {
                wall.Append(pool[index]);
            }

            foreach (Tile tile in spare)
            {
                wall.Append(tile);
            }

            Assert.Equal(13, responderPlayer.Hand.Count);
            int handSlot = bankerPlayer.Hand.IndexOf(candidate);
            Assert.True(handSlot >= 0);
            return (candidate, handSlot);
        }

        throw new InvalidOperationException($"seed 的局面里找不到可摆 {copies} 张响应的牌种。");
    }

    /// <summary>一局摆好后的只读视图：会话、响应/非响应座位、载荷与登记表请求。</summary>
    private readonly record struct Window(
        GameSession Session,
        byte Responder,
        byte NonResponder,
        RequestOpenedPayload Payload,
        PendingRequest RegistryRequest);
}
