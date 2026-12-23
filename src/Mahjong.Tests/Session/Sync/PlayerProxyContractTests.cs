using Mahjong.Core.Flow;
using Mahjong.Core.Rules;
using Mahjong.Session.Sync;
using Xunit;

namespace Mahjong.Tests.Session.Sync;

/// <summary>
/// 覆盖 M2.6 T-2 判据 C6 与 C7：每座独立 IPlayerProxy、LocalUiPlayerProxy 在无合法响应时不弹 UI 且不产 Pass、
/// BotPlayerProxy 复用 SimpleBotPolicy 且在 10Hz 下保持 3 tick 延迟与确定性，以及 Remote/Spectator 代理契约。
/// </summary>
public sealed class PlayerProxyContractTests
{
    private static Tile MakeTile(ushort physicalId)
    {
        ushort typeId = (ushort)((physicalId - 1) / 4);
        TileType type = typeId switch
        {
            <= 8 => new TileType(typeId, SuitType.Character, (byte)(typeId + 1)),
            <= 17 => new TileType(typeId, SuitType.Dot, (byte)(typeId - 8)),
            <= 26 => new TileType(typeId, SuitType.Bamboo, (byte)(typeId - 17)),
            <= 30 => new TileType(typeId, SuitType.Wind, (byte)(typeId - 26)),
            _ => new TileType(typeId, SuitType.Dragon, (byte)(typeId - 30)),
        };
        return new Tile(physicalId, type);
    }

    private static (GameState state, Tile discardedTile) BuildDiscardResponseScenario(bool seat1HasPair)
    {
        var state = new GameState();
        state.CurrentSeat = 0;

        // 给牌墙留一张牌（明杠需要牌墙非空）
        state.Wall.Append(MakeTile(136));

        // 座位 0 弃出一张 1 万（id=1）
        Tile discarded = MakeTile(1);
        state.Players[0].Discards.Append(discarded);

        // 座位 1 持有 13 张手牌
        if (seat1HasPair)
        {
            // 2 张 1 万（id=2, 3）+ 11 张其他不冲突牌
            state.Players[1].Hand.Append(MakeTile(2));
            state.Players[1].Hand.Append(MakeTile(3));
            for (int i = 0; i < 11; i++)
            {
                state.Players[1].Hand.Append(MakeTile((ushort)(20 + (i * 4))));
            }
        }
        else
        {
            // 无任何 1 万，13 张互不重复牌
            for (int i = 0; i < 13; i++)
            {
                state.Players[1].Hand.Append(MakeTile((ushort)(20 + (i * 4))));
            }
        }

        return (state, discarded);
    }

    private static GameState BuildTurnActionScenario(byte activeSeat)
    {
        var state = new GameState();
        state.CurrentSeat = activeSeat;
        for (int i = 0; i < 14; i++)
        {
            state.Players[activeSeat].Hand.Append(MakeTile((ushort)(1 + (i * 4))));
        }

        return state;
    }

    [Fact]
    public void LocalUiPlayerProxy_DoesNotOpenUiOrEmitPass_WhenNoLegalDiscardOrRobbingKongResponse()
    {
        var wins = new StubWinChecker(canWin: false);
        var verifier = new CardAndSkillVerifier(wins);
        var proxy = new LocalUiPlayerProxy(seat: 1, wins);

        int openCount = 0;
        proxy.PromptOpened += (_, _) => openCount++;

        // 1. DiscardResponse 无合法碰/杠：不弹 UI、不产 Pass
        (GameState discardState, Tile discarded) = BuildDiscardResponseScenario(seat1HasPair: false);
        var discardCtx = new DecisionContext(DecisionId: 10, DecisionKind.DiscardResponse, StartTick: 5, DeadlineTick: 155, TargetTile: discarded);
        proxy.BeginDecision(discardCtx, discardState, verifier);

        Assert.False(proxy.IsPromptOpen);
        Assert.Null(proxy.ActiveDecision);
        Assert.Equal(AllowedVerbs.None, proxy.AvailableVerbs);
        Assert.Equal(0, openCount);
        Assert.False(proxy.TryPollSubmission(10, out _));

        // 2. RobbingKongResponse 不可抢杠胡：不弹 UI、不产 Pass
        var robbingCtx = new DecisionContext(DecisionId: 11, DecisionKind.RobbingKongResponse, StartTick: 6, DeadlineTick: 156, TargetTile: MakeTile(4));
        proxy.BeginDecision(robbingCtx, discardState, verifier);

        Assert.False(proxy.IsPromptOpen);
        Assert.Equal(0, openCount);
        Assert.False(proxy.TryPollSubmission(11, out _));
    }

    [Fact]
    public void LocalUiPlayerProxy_OpensUiAndSubmitsValidCommand_WhenLegalResponseOrTurnActionExists()
    {
        var wins = new StubWinChecker(canWin: true);
        var verifier = new CardAndSkillVerifier(wins);
        var proxy = new LocalUiPlayerProxy(seat: 1, wins);

        int openCount = 0;
        int closeCount = 0;
        proxy.PromptOpened += (_, _) => openCount++;
        proxy.PromptClosed += _ => closeCount++;

        // 1. DiscardResponse 有对子可碰：弹 UI（Pong | Pass），拒绝非法动词，接受 Pong
        (GameState discardState, Tile discarded) = BuildDiscardResponseScenario(seat1HasPair: true);
        var discardCtx = new DecisionContext(DecisionId: 20, DecisionKind.DiscardResponse, StartTick: 10, DeadlineTick: 160, TargetTile: discarded);
        proxy.BeginDecision(discardCtx, discardState, verifier);

        Assert.True(proxy.IsPromptOpen);
        Assert.Equal(AllowedVerbs.Pong | AllowedVerbs.Pass, proxy.AvailableVerbs);
        Assert.Equal(1, openCount);
        Assert.False(proxy.SubmitFromUi(20, CommandVerb.Discard, slot: 0));
        Assert.True(proxy.SubmitFromUi(20, CommandVerb.Pong));
        Assert.True(proxy.TryPollSubmission(20, out GameCommand cmd));
        Assert.Equal((byte)1, cmd.Seat);
        Assert.Equal(CommandVerb.Pong, cmd.Verb);
        Assert.Equal(20, cmd.RequestId);
        Assert.False(proxy.TryPollSubmission(20, out _)); // 只消费一次

        proxy.EndDecision(20);
        Assert.False(proxy.IsPromptOpen);
        Assert.Equal(1, closeCount);

        // 2. RobbingKongResponse 可抢杠胡：弹 UI（Win | Pass）
        var robbingCtx = new DecisionContext(DecisionId: 21, DecisionKind.RobbingKongResponse, StartTick: 12, DeadlineTick: 162, TargetTile: MakeTile(4));
        proxy.BeginDecision(robbingCtx, discardState, verifier);
        Assert.True(proxy.IsPromptOpen);
        Assert.Equal(AllowedVerbs.Win | AllowedVerbs.Pass, proxy.AvailableVerbs);
        Assert.True(proxy.SubmitFromUi(21, CommandVerb.Win));
        Assert.True(proxy.TryPollSubmission(21, out GameCommand robCmd));
        Assert.Equal(CommandVerb.Win, robCmd.Verb);
    }

    [Fact]
    public void BotPlayerProxy_ReusesSimpleBotPolicy_WithOneSecondDelayAt10HzAndDeterminism()
    {
        Assert.Equal(10, BotPlayerProxy.ComputeDelayTicks(10));
        Assert.Equal(1, BotPlayerProxy.ComputeDelayTicks(1));
        Assert.Equal(20, BotPlayerProxy.ComputeDelayTicks(20));

        var wins = new StubWinChecker(canWin: false);
        var verifier = new CardAndSkillVerifier(wins);

        long currentTick = 10;
        var bot = new BotPlayerProxy(seat: 2, wins, verifier, tickRate: 10, () => currentTick);
        Assert.Equal((byte)2, bot.Seat);
        Assert.Equal(10, bot.DelayTicks);

        GameState state = BuildTurnActionScenario(activeSeat: 2);
        var turnCtx = new DecisionContext(DecisionId: 30, DecisionKind.TurnAction, StartTick: 10, DeadlineTick: 610, TargetTile: null);
        bot.BeginDecision(turnCtx, state, verifier);

        // tick 10..19 均不到期
        for (long tick = 10; tick < 20; tick++)
        {
            currentTick = tick;
            Assert.False(bot.TryPollSubmission(30, out _));
        }

        // tick 20（+10 tick = 1 秒）到期，按 SimpleBotPolicy 确定性打出 0 号槽位牌
        currentTick = 20;
        Assert.True(bot.TryPollSubmission(30, out GameCommand firstRun));
        Assert.Equal((byte)2, firstRun.Seat);
        Assert.Equal(CommandVerb.Discard, firstRun.Verb);
        Assert.Equal(0, firstRun.Slot);
        Assert.Equal(state.Players[2].Hand[0].Id, firstRun.CardId);
        Assert.False(bot.TryPollSubmission(30, out _));

        // 重复跑一遍同输入，产出完全一致（确定性、零随机消费）
        long tick2 = 10;
        var bot2 = new BotPlayerProxy(seat: 2, wins, verifier, tickRate: 10, () => tick2);
        bot2.BeginDecision(turnCtx, state, verifier);
        tick2 = 20;
        Assert.True(bot2.TryPollSubmission(30, out GameCommand secondRun));
        Assert.Equal(firstRun, secondRun);
    }

    [Fact]
    public void RemotePlayerProxy_SupportsNetworkSubmissionIdempotencyAndBotTakeover()
    {
        var wins = new StubWinChecker(canWin: false);
        var verifier = new CardAndSkillVerifier(wins);

        long tick = 50;
        var fallbackBot = new BotPlayerProxy(seat: 3, wins, verifier, tickRate: 10, () => tick);
        var remote = new RemotePlayerProxy(seat: 3, fallbackBot);

        GameState state = BuildTurnActionScenario(activeSeat: 3);
        var ctx = new DecisionContext(DecisionId: 40, DecisionKind.TurnAction, StartTick: 50, DeadlineTick: 650, TargetTile: null);
        remote.BeginDecision(ctx, state, verifier);

        // 拒绝错误座位与错误决策号
        Assert.False(remote.EnqueueRemoteCommand(new GameCommand(1, 50, Seat: 0, CommandVerb.Discard, 0, 1, RequestId: 40)));
        Assert.False(remote.EnqueueRemoteCommand(new GameCommand(1, 50, Seat: 3, CommandVerb.Discard, 0, 1, RequestId: 99)));

        // 首次接受，重复提交幂等拒绝
        var validCmd = new GameCommand(1, 50, Seat: 3, CommandVerb.Discard, 1, state.Players[3].Hand[1].Id, RequestId: 40);
        Assert.True(remote.EnqueueRemoteCommand(validCmd));
        Assert.False(remote.EnqueueRemoteCommand(validCmd));
        Assert.True(remote.TryPollSubmission(40, out GameCommand polled));
        Assert.Equal(validCmd, polled);
        remote.EndDecision(40);

        // 切换托管：由 fallbackBot 在 takeoverTick + 10（10Hz = 1 秒）后产出决策
        var ctx2 = new DecisionContext(DecisionId: 41, DecisionKind.TurnAction, StartTick: 60, DeadlineTick: 660, TargetTile: null);
        tick = 65;
        remote.BeginDecision(ctx2, state, verifier);
        remote.SetBotControlled(true, takeoverTick: 65);
        Assert.True(remote.IsBotControlled);
        Assert.False(remote.EnqueueRemoteCommand(new GameCommand(2, 65, Seat: 3, CommandVerb.Discard, 0, 1, RequestId: 41)));

        tick = 74;
        Assert.False(remote.TryPollSubmission(41, out _));
        tick = 75;
        Assert.True(remote.TryPollSubmission(41, out GameCommand botCmd));
        Assert.Equal(CommandVerb.Discard, botCmd.Verb);
        Assert.Equal((byte)3, botCmd.Seat);
    }

    [Fact]
    public void SpectatorNullProxy_NeverProducesSubmissions()
    {
        var wins = new StubWinChecker(canWin: false);
        var verifier = new CardAndSkillVerifier(wins);
        var spectator = new SpectatorNullProxy(seat: 0);

        GameState state = BuildTurnActionScenario(activeSeat: 0);
        var ctx = new DecisionContext(DecisionId: 1, DecisionKind.TurnAction, StartTick: 1, DeadlineTick: 601, TargetTile: null);
        spectator.BeginDecision(ctx, state, verifier);
        Assert.False(spectator.TryPollSubmission(1, out _));
        spectator.EndDecision(1);
    }

    [Fact]
    public void LocalUiPlayerProxy_DisallowsWinAndKong_WhenAllowWinAndKongIsFalse()
    {
        var wins = new StubWinChecker(canWin: true);
        var verifier = new CardAndSkillVerifier(wins);
        var proxy = new LocalUiPlayerProxy(seat: 0, wins);

        GameState state = BuildTurnActionScenario(activeSeat: 0);
        var ctx = new DecisionContext(
            DecisionId: 99,
            DecisionKind.TurnAction,
            StartTick: 1,
            DeadlineTick: 601,
            TargetTile: null,
            AllowWinAndKong: false);

        proxy.BeginDecision(ctx, state, verifier);
        Assert.True(proxy.IsPromptOpen);
        Assert.True((proxy.AvailableVerbs & AllowedVerbs.Discard) != 0);
        Assert.False((proxy.AvailableVerbs & AllowedVerbs.Win) != 0);
        Assert.False((proxy.AvailableVerbs & AllowedVerbs.Kong) != 0);
    }

    private sealed class StubWinChecker(bool canWin) : IWinChecker
    {
        public bool IsWin(IReadOnlyList<Tile> hand, IReadOnlyList<Meld> melds, TileType joker = default) => canWin;

        public IReadOnlyList<TileType> GetWinningTypes(IReadOnlyList<Tile> hand, IReadOnlyList<Meld> melds, TileType joker = default) =>
            Array.Empty<TileType>();

        public bool IsSevenPairs(IReadOnlyList<Tile> hand, TileType joker = default) => false;

        public IReadOnlyList<TileType> GetSevenPairsWinningTypes(IReadOnlyList<Tile> hand, TileType joker = default) =>
            Array.Empty<TileType>();

        public bool IsThirteenOrphans(IReadOnlyList<Tile> hand, TileType joker = default) => false;

        public IReadOnlyList<TileType> GetThirteenOrphansWinningTypes(IReadOnlyList<Tile> hand, TileType joker = default) =>
            Array.Empty<TileType>();
    }
}
