using Mahjong.Core.Flow;
using Mahjong.Core.Rules;
using Mahjong.Session;
using Mahjong.Tests.Content.Tables;
using Mahjong.Tests.Session.Support;
using Xunit;

namespace Mahjong.Tests.Session.Flow;

/// <summary>
/// 自摸可胡同时可自杠（补杠 / 暗杠）的单一决策窗测试：
/// 1) 摸牌既能自摸又能补杠/暗杠时，Win 请求窗合并开放 Win | Kong | Pass，不分成两次弹窗；
/// 2) 对合并窗应答 Pass 后，后续 Discard 请求只允许 Discard，不再重复出现 AllowedVerbs.Kong；
/// 3) 对合并窗直接应答 Kong 会执行补杠/暗杠并在补牌后重新判定新摸牌的自摸/弃牌窗口。
/// </summary>
[Collection("table-catalog")]
public sealed class SelfWinAndKongWindowTests
{
    private const ushort SevenDotType = 15; // 七筒
    private const ushort FourDotType = 12;  // 四筒

    private readonly TableCatalogFixture _fixture;

    public SelfWinAndKongWindowTests(TableCatalogFixture fixture) => _fixture = fixture;

    [Fact]
    public void SupplementKongAndSelfWin_OpensSingleWinKongPassWindow_AndPassDropsKongOnDiscard()
    {
        RunPassDoesNotRePromptKong(isConcealedKong: false);
    }

    [Fact]
    public void ConcealedKongAndSelfWin_OpensSingleWinKongPassWindow_AndPassDropsKongOnDiscard()
    {
        RunPassDoesNotRePromptKong(isConcealedKong: true);
    }

    [Fact]
    public void SupplementKongAndSelfWin_AcceptsKongInWinWindow_AndReEvaluatesSupplementDraw()
    {
        RunKongInsideWinWindowCommitsAndReEvaluates(isConcealedKong: false, expectedKind: MeldKind.KongSupplement);
    }

    [Fact]
    public void ConcealedKongAndSelfWin_AcceptsKongInWinWindow_AndReEvaluatesSupplementDraw()
    {
        RunKongInsideWinWindowCommitsAndReEvaluates(isConcealedKong: true, expectedKind: MeldKind.KongConcealed);
    }

    private void RunPassDoesNotRePromptKong(bool isConcealedKong)
    {
        SessionDriver driver = StartManualSession(seed: 41);
        byte targetSeat = Next(BankerOf(driver), 2);
        byte prevSeat = Previous(targetSeat);

        AdvanceToPrevSeatDiscardAndArrange(driver, targetSeat, prevSeat, isConcealedKong);

        PendingRequest winWindow = WaitNextRequestForSeat(driver, targetSeat, passPongWindow: true);
        Assert.Equal(RequestKind.Win, winWindow.Kind);
        Assert.Equal(AllowedVerbs.Win | AllowedVerbs.Kong | AllowedVerbs.Pass, winWindow.Allowed);

        SubmitChecked(driver, winWindow.Seat, CommandVerb.Pass, winWindow.RequestId);

        PendingRequest discardAfterPass = WaitNextRequestForSeat(driver, targetSeat, passPongWindow: false);
        Assert.Equal(RequestKind.Discard, discardAfterPass.Kind);
        Assert.Equal(AllowedVerbs.Discard, discardAfterPass.Allowed);
    }

    private void RunKongInsideWinWindowCommitsAndReEvaluates(bool isConcealedKong, MeldKind expectedKind)
    {
        SessionDriver driver = StartManualSession(seed: 47);
        byte targetSeat = Next(BankerOf(driver), 2);
        byte prevSeat = Previous(targetSeat);

        AdvanceToPrevSeatDiscardAndArrange(driver, targetSeat, prevSeat, isConcealedKong);

        PendingRequest firstWinWindow = WaitNextRequestForSeat(driver, targetSeat, passPongWindow: true);
        Assert.Equal(RequestKind.Win, firstWinWindow.Kind);
        Assert.Equal(AllowedVerbs.Win | AllowedVerbs.Kong | AllowedVerbs.Pass, firstWinWindow.Allowed);

        SubmitChecked(driver, firstWinWindow.Seat, CommandVerb.Kong, firstWinWindow.RequestId);

        PendingRequest postKongWindow = WaitNextRequestForSeat(driver, targetSeat, passPongWindow: false);
        bool hasMeldEvent = driver.Events.Any(ev =>
            ev.Kind == SessionEventKind.Meld
            && SessionEventPayloadReader.ReadMeld(ev) is { Seat: var s, Kind: var k }
            && s == targetSeat
            && k == expectedKind);
        Assert.True(hasMeldEvent, $"Expected {expectedKind} meld event after Kong inside Win window.");

        Assert.Equal(RequestKind.Win, postKongWindow.Kind);
        Assert.Equal(AllowedVerbs.Win | AllowedVerbs.Pass, postKongWindow.Allowed);
    }

    private SessionDriver StartManualSession(ulong seed)
    {
        GameSession session = SessionTestSupport.Create(
            new SessionConfig(HumanSeat: null, BotCount: 4),
            _fixture.Catalog,
            seed);
        SessionDriver driver = SessionTestSupport.CreateDriver(session, _fixture.Catalog);
        session.Start();
        driver.StepOnce();
        return driver;
    }

    private static void AdvanceToPrevSeatDiscardAndArrange(
        SessionDriver driver,
        byte targetSeat,
        byte prevSeat,
        bool isConcealedKong)
    {
        for (int guard = 0; guard < 128; guard++)
        {
            while (driver.Session.ActiveRequests.Count == 0)
            {
                driver.StepOnce();
            }

            PendingRequest req = driver.Session.ActiveRequests[0];
            if (req.Kind == RequestKind.Discard && req.Seat == prevSeat)
            {
                ArrangeSelfWinAndKong(driver.Session.State, targetSeat, isConcealedKong);
                SubmitLegalDiscard(driver, req);
                return;
            }

            if (req.Kind == RequestKind.Discard)
            {
                SubmitLegalDiscard(driver, req);
            }
            else
            {
                SubmitChecked(driver, req.Seat, CommandVerb.Pass, req.RequestId);
            }

            driver.StepOnce();
        }

        Assert.Fail("Did not reach target previous seat discard within step budget.");
    }

    private static PendingRequest WaitNextRequestForSeat(
        SessionDriver driver,
        byte targetSeat,
        bool passPongWindow)
    {
        for (int guard = 0; guard < 64; guard++)
        {
            driver.StepOnce();
            if (driver.Session.ActiveRequests.Count == 0)
            {
                continue;
            }

            PendingRequest req = driver.Session.ActiveRequests[0];
            if (req.Seat == targetSeat && !(passPongWindow && req.Kind == RequestKind.Pong))
            {
                return req;
            }

            if (req.Kind == RequestKind.Discard)
            {
                SubmitLegalDiscard(driver, req);
            }
            else
            {
                SubmitChecked(driver, req.Seat, CommandVerb.Pass, req.RequestId);
            }
        }

        Assert.Fail($"Seat {targetSeat} did not receive next request.");
        return default;
    }

    private static void SubmitLegalDiscard(SessionDriver driver, PendingRequest req)
    {
        int slot = SessionTestSupport.FirstLegalDiscardSlot(driver.Session, driver.Verifier, req.Seat);
        Assert.True(slot >= 0, $"Seat {req.Seat} has no legal discard.");
        SubmitResult res = driver.Session.Submit(
            SessionTestSupport.Command(req.Seat, CommandVerb.Discard, req.RequestId, slot));
        Assert.True(res.Accepted, res.Reason);
    }

    private static void SubmitChecked(SessionDriver driver, byte seat, CommandVerb verb, long requestId)
    {
        SubmitResult res = driver.Session.Submit(SessionTestSupport.Command(seat, verb, requestId));
        Assert.True(res.Accepted, res.Reason);
    }

    private static void ArrangeSelfWinAndKong(GameState state, byte targetSeat, bool isConcealedKong)
    {
        PlayerState target = state.Players[targetSeat];
        target.Melds.Clear();

        List<Tile> hand =
        [
            MakeTile(0, 0), MakeTile(0, 1), MakeTile(0, 2),       // 1万×3
            MakeTile(3, 0), MakeTile(3, 1), MakeTile(3, 2),       // 4万×3
            MakeTile(13, 0),                                      // 5筒
            MakeTile(14, 0),                                      // 6筒
            MakeTile(20, 0), MakeTile(20, 1),                     // 3条×2 (将)
        ];

        if (isConcealedKong)
        {
            hand.Add(MakeTile(SevenDotType, 0));
            hand.Add(MakeTile(SevenDotType, 1));
            hand.Add(MakeTile(SevenDotType, 2));
        }
        else
        {
            target.Melds.Add(new Meld(
                MeldKind.Pong,
                new[]
                {
                    MakeTile(SevenDotType, 0),
                    MakeTile(SevenDotType, 1),
                    MakeTile(SevenDotType, 2),
                },
                opened: true,
                targetSeat: Next(targetSeat, 1)));
        }

        target.Hand.Clear();
        foreach (Tile tile in hand)
        {
            target.Hand.Append(tile);
        }

        // 第 4 张七筒放到牌墙头（确保与前三张物理 id 不同），四筒放到牌墙尾（杠后补牌再自摸）。
        ushort[] excludeIds = target.Hand.Items.Concat(target.Melds.SelectMany(m => m.Tiles)).Select(t => t.Id).ToArray();
        MoveTileToHead(state, SevenDotType, excludeIds);
        MoveTileToTail(state, FourDotType, excludeIds);

        // 其他非当前出牌座清空成散牌，防止在 targetSeat 补杠时触发抢杠胡中断主断言。
        foreach (PlayerState player in state.Players)
        {
            if (player.Seat == targetSeat || player.Seat == Previous(targetSeat))
            {
                continue;
            }

            player.Melds.Clear();
            player.Hand.Clear();
            ushort[] junk = [1, 4, 7, 10, 16, 19, 22, 25, 27, 28, 29, 30, 32];
            for (int i = 0; i < junk.Length; i++)
            {
                player.Hand.Append(MakeTile(junk[i], 0));
            }
        }
    }

    private static void MoveTileToHead(GameState state, ushort typeId, ushort[] excludeIds)
    {
        Tile target = FindOrCreateWallTile(state, typeId, excludeIds, out int foundIndex);
        if (foundIndex >= 0)
        {
            state.Wall.RemoveAt(foundIndex);
        }

        Tile[] rest = state.Wall.Items.ToArray();
        state.Wall.Clear();
        state.Wall.Append(target);
        foreach (Tile tile in rest)
        {
            state.Wall.Append(tile);
        }
    }

    private static void MoveTileToTail(GameState state, ushort typeId, ushort[] excludeIds)
    {
        Tile target = FindOrCreateWallTile(state, typeId, excludeIds, out int foundIndex);
        if (foundIndex >= 0)
        {
            state.Wall.RemoveAt(foundIndex);
        }

        state.Wall.Append(target);
    }

    private static Tile FindOrCreateWallTile(GameState state, ushort typeId, ushort[] excludeIds, out int foundIndex)
    {
        for (int index = 0; index < state.Wall.Count; index++)
        {
            if (state.Wall[index].Type.Id == typeId && !excludeIds.Contains(state.Wall[index].Id))
            {
                foundIndex = index;
                return state.Wall[index];
            }
        }

        foundIndex = -1;
        for (int copy = 3; copy >= 0; copy--)
        {
            Tile candidate = MakeTile(typeId, copy);
            if (!excludeIds.Contains(candidate.Id))
            {
                return candidate;
            }
        }

        return MakeTile(typeId, 3);
    }

    private static byte BankerOf(SessionDriver driver)
    {
        SessionEvent started = driver.Events.First(e => e.Kind == SessionEventKind.RoundStarted);
        return SessionEventPayloadReader.ReadRoundStarted(started).BankerSeat;
    }

    private static byte Next(byte seat, int offset) => (byte)((seat + offset) % GameState.PlayerCount);

    private static byte Previous(byte seat) => (byte)((seat + GameState.PlayerCount - 1) % GameState.PlayerCount);

    private static Tile MakeTile(ushort typeId, int copy) =>
        new((ushort)((typeId * 4) + copy + 1), TypeOf(typeId));

    private static TileType TypeOf(ushort typeId) => typeId switch
    {
        <= 8 => new TileType(typeId, SuitType.Character, (byte)(typeId + 1)),
        <= 17 => new TileType(typeId, SuitType.Dot, (byte)(typeId - 8)),
        <= 26 => new TileType(typeId, SuitType.Bamboo, (byte)(typeId - 17)),
        <= 30 => new TileType(typeId, SuitType.Wind, (byte)(typeId - 26)),
        _ => new TileType(typeId, SuitType.Dragon, (byte)(typeId - 30)),
    };
}
