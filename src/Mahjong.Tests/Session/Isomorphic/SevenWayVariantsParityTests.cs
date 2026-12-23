using Mahjong.Core.Content;
using Mahjong.Core.Flow;
using Mahjong.Core.Rules;
using Mahjong.Session;
using Mahjong.Session.Sync;
using Mahjong.Tests.Content.Tables;
using Mahjong.Tests.Session.Support;
using Xunit;

namespace Mahjong.Tests.Session.Isomorphic;

/// <summary>
/// M2.6 T-3b 判据 C1–C4、C6、C8 定向全变体七端内存对拍测试：
/// 覆盖 Mirror RNG 硬约束、500 步高速追帧零本地超时、默认 IDecisionTraceRecorder=null 零分配路径、
/// 以及自摸、七对、无鬼、碰/明杠/暗杠/双碰显式槽位补杠、抢杠胡、杠上开花承包、12 张承包、
/// 跟庄、连庄、中马、流局、超时自动出牌与托管 SeatControl 同步。
/// </summary>
[Collection("table-catalog")]
public sealed class SevenWayVariantsParityTests
{
    private readonly TableCatalogFixture _fixture;

    public SevenWayVariantsParityTests(TableCatalogFixture fixture) => _fixture = fixture;

    // ------------------------------------------------------------------ C1 & C8 基础约束

    [Fact]
    public void C1_Constructor_EnforcesRngNullInMirror_AndNonNullInAuthority()
    {
        SessionConfig config = new(HumanSeat: null, BotCount: 4, TickRate: 10);
        var wins = new WinChecker(_fixture.Catalog);
        IPlayerProxy[] proxies =
        [
            new SpectatorNullProxy(0),
            new SpectatorNullProxy(1),
            new SpectatorNullProxy(2),
            new SpectatorNullProxy(3),
        ];

        // Mirror 传入非 null RNG 必须立即抛 ArgumentException
        var mirrorChannel = new MirrorSyncChannel(SyncStreamViewer.ForSeat(0));
        Assert.Throws<ArgumentException>(() => new GameSession(
            config,
            SessionTestSupport.Content,
            wins,
            new Pcg32(1),
            mirrorChannel,
            proxies));

        // Authority 传入 null RNG 必须立即抛 ArgumentNullException
        var authorityChannel = new AuthoritySyncChannel(new SyncStreamHub());
        Assert.Throws<ArgumentNullException>(() => new GameSession(
            config,
            SessionTestSupport.Content,
            wins,
            rng: null,
            authorityChannel,
            proxies));
    }

    [Fact]
    public void C1_Mirror_Rapid500StepsWithoutAnswer_NeverTriggersLocalTimeout()
    {
        SessionConfig config = new(HumanSeat: 0, BotCount: 3, TickRate: 10, TurnTimeoutTicks: 20, ResponseTimeoutTicks: 20);
        var humanProxy = new LocalUiPlayerProxy(0, new WinChecker(_fixture.Catalog), ResolveJoker(SessionTestSupport.Content));
        var harness = new SevenWayParityHarness(
            SessionTestSupport.Content,
            _fixture.Catalog,
            seed: 42,
            config: config,
            authorityProxies: BuildAuthorityProxiesWithCustomSeat0(config, SessionTestSupport.Content, humanProxy));

        // 权威走 1 tick 进入第 1 个 TurnAction（此时真人未提交，未到超时），镜像消费至进入同一决策点。
        harness.StartAll();
        harness.StepAndVerify();

        // 找到当前正在等待出牌的座位镜像（或全景镜像），在不投递新 ActionAnswer 的情况下单帧高速推进 500 步。
        GameSession panorama = harness.PanoramaMirror;
        long decisionBefore = panorama.CurrentDecisionId;
        long? activeBefore = panorama.ActiveDecision?.DecisionId;
        long stepTick = panorama.Tick;

        for (int i = 0; i < 500; i++)
        {
            panorama.Step(++stepTick);
        }

        // 绝不因本地 Step 次数超过 TurnTimeoutTicks(20) 而误触发超时或推进决策点。
        Assert.Equal(decisionBefore, panorama.CurrentDecisionId);
        Assert.Equal(activeBefore, panorama.ActiveDecision?.DecisionId);
        Assert.False(panorama.IsGameOver);
    }

    [Fact]
    public void C8_ProductionDefaultTraceRecorderNull_RunsFullGameWithZeroDesync()
    {
        // 不注入 IDecisionTraceRecorder（默认 null），验证生产零分配路径下权威与全景镜像终局逐字节一致。
        GameSession authority = LocalSessionFactory.CreateFourBots(
            SessionTestSupport.Content,
            _fixture.Catalog,
            seed: 9);
        var panoramaChannel = new MirrorSyncChannel(SyncStreamViewer.Panorama);
        GameSession panorama = LocalSessionFactory.CreateMirror(
            new SessionConfig(HumanSeat: null, BotCount: 4, TickRate: 10),
            SessionTestSupport.Content,
            _fixture.Catalog,
            panoramaChannel);

        authority.Start();
        panorama.Start();

        long authTick = 0;
        long mirrorTick = 0;
        while (!authority.IsGameOver)
        {
            authority.Step(++authTick);
            panoramaChannel.PullFrom(authority.StreamHub!.ForPanorama());
            while (panoramaChannel.PendingCount > 0 || panoramaChannel.PendingSeatControlCount > 0)
            {
                panorama.Step(++mirrorTick);
            }
        }

        Assert.True(panorama.IsGameOver);
        Assert.Equal(
            StateHash.ComputePublicView(authority.State, ZoneId.PublicSeat),
            StateHash.ComputePublicView(panorama.State, ZoneId.PublicSeat));
    }

    // ------------------------------------------------------------------ C3 / C4 / C6 定向全变体七端对拍

    [Fact]
    public void C3_C4_SelfDrawn_WithJoker_And_SevenPairs_And_NoJoker_SevenWayParity()
    {
        // 1. 普通自摸（有鬼红中）+ 中马 + 第 2 局连庄奖励
        ushort[] selfDrawnDeck = BuildSelfDrawnDeck(withJoker: true, sevenPairs: false, horseMatchesBanker: true);
        RunRiggedMultiStepAndVerify(
            SessionTestSupport.Content,
            [selfDrawnDeck, selfDrawnDeck],
            scriptedAction: (session, req) =>
            {
                if (req.Kind == RequestKind.Win && (req.Allowed & AllowedVerbs.Win) != 0)
                {
                    return new GameCommand(1, 0, req.Seat, CommandVerb.Win, 0, 0, req.DecisionId);
                }

                return new GameCommand(1, 0, req.Seat, CommandVerb.Discard, 0, 0, req.DecisionId);
            },
            stopCondition: session => session.RoundResults.Count >= 2,
            assertFinal: (auth, _, _, _) =>
            {
                RoundResult r1 = auth.RoundResults[0];
                RoundResult r2 = auth.RoundResults[1];
                Assert.Equal((byte)0, r1.WinnerSeat);
                Assert.True((r1.ActionType & ScoreActionType.SelfDrawn) != 0);
                Assert.True((r1.ActionType & ScoreActionType.HorseWinner) != 0);
                Assert.Equal((byte)0, r2.WinnerSeat);
                Assert.True((r2.ActionType & ScoreActionType.DealerStreak) != 0);
            });

        // 2. 七对自摸
        RunRiggedSingleRoundAndVerify(
            SessionTestSupport.Content,
            BuildSelfDrawnDeck(withJoker: false, sevenPairs: true, horseMatchesBanker: false),
            scriptedAction: (session, req) =>
            {
                if (req.Kind == RequestKind.Win && (req.Allowed & AllowedVerbs.Win) != 0)
                {
                    return new GameCommand(1, 0, req.Seat, CommandVerb.Win, 0, 0, req.DecisionId);
                }

                return new GameCommand(1, 0, req.Seat, CommandVerb.Discard, 0, 0, req.DecisionId);
            },
            assertRoundResult: res =>
            {
                Assert.Equal((byte)0, res.WinnerSeat);
                Assert.True((res.ActionType & ScoreActionType.SevenPairs) != 0);
            });

        // 3. 无鬼自摸（手牌不含鬼牌，触发 ScoreActionType.NoJoker）
        RunRiggedSingleRoundAndVerify(
            SessionTestSupport.Content,
            BuildSelfDrawnDeck(withJoker: false, sevenPairs: false, horseMatchesBanker: false),
            scriptedAction: (session, req) =>
            {
                if (req.Kind == RequestKind.Win && (req.Allowed & AllowedVerbs.Win) != 0)
                {
                    return new GameCommand(1, 0, req.Seat, CommandVerb.Win, 0, 0, req.DecisionId);
                }

                return new GameCommand(1, 0, req.Seat, CommandVerb.Discard, 0, 0, req.DecisionId);
            },
            assertRoundResult: res =>
            {
                Assert.Equal((byte)0, res.WinnerSeat);
                Assert.True((res.ActionType & ScoreActionType.SelfDrawn) != 0);
                Assert.True((res.ActionType & ScoreActionType.NoJoker) != 0);
            });
    }

    [Fact]
    public void C3_C4_ThirteenOrphans_SelfDrawn_And_RobbingKong_SevenWayParity()
    {
        // 1. 十三幺自摸（含红中鬼牌：每家 -26，赢家 +78；4 张马牌均为 2万 映射座 1，不中座 0）
        ushort[] selfDrawnDeck = AssembleDeck(
            seat0Hand:
            [
                PhysicalId(0, 0), PhysicalId(8, 0), PhysicalId(9, 0), PhysicalId(17, 0),
                PhysicalId(18, 0), PhysicalId(26, 0), PhysicalId(27, 0), PhysicalId(28, 0),
                PhysicalId(29, 0), PhysicalId(30, 0), PhysicalId(31, 0), PhysicalId(32, 0),
                PhysicalId(33, 0),
            ],
            seat1Hand: [],
            seat2Hand: [],
            seat3Hand: [],
            wallHead:
            [
                PhysicalId(0, 1),
                PhysicalId(1, 0), PhysicalId(1, 1), PhysicalId(1, 2), PhysicalId(1, 3),
            ]);

        RunRiggedSingleRoundAndVerify(
            SessionTestSupport.Content,
            selfDrawnDeck,
            scriptedAction: (session, req) =>
            {
                if (req.Kind == RequestKind.Win && (req.Allowed & AllowedVerbs.Win) != 0)
                {
                    return new GameCommand(1, 0, req.Seat, CommandVerb.Win, 0, 0, req.DecisionId);
                }

                return new GameCommand(1, 0, req.Seat, CommandVerb.Discard, FindFirstNonJokerSlot(session.State.Players[req.Seat]), 0, req.DecisionId);
            },
            assertRoundResult: res =>
            {
                Assert.Equal((byte)0, res.WinnerSeat);
                Assert.Equal(new short[] { 78, -26, -26, -26 }, res.ScoreDelta.ToArray());
                Assert.Equal(ScoreActionType.SelfDrawn | ScoreActionType.ThirteenOrphans, res.ActionType);
                Assert.Equal(ScoreActionType.SelfDrawn | ScoreActionType.ThirteenOrphans, res.SeatActionTypes[0]);
            });

        // 2. 十三幺抢杠（座 0 补杠 1万，座 1 抢杠成十三幺且含红中鬼牌：包三家 78 + 跟庄 1 = 79；4 张马牌均为 3万 映射座 2，不中座 1）
        ushort[] robbingKongDeck = AssembleDeck(
            seat0Hand: [PhysicalId(0, 0), PhysicalId(0, 1)],
            seat1Hand:
            [
                PhysicalId(8, 0), PhysicalId(9, 0), PhysicalId(17, 0), PhysicalId(18, 0),
                PhysicalId(26, 0), PhysicalId(27, 0), PhysicalId(28, 0), PhysicalId(29, 0),
                PhysicalId(30, 0), PhysicalId(31, 0), PhysicalId(32, 0), PhysicalId(33, 0),
                PhysicalId(8, 1),
            ],
            seat2Hand: [PhysicalId(0, 2)],
            seat3Hand: [],
            wallHead:
            [
                PhysicalId(0, 3),
                PhysicalId(1, 0),
                PhysicalId(1, 1),
                PhysicalId(1, 2),
                PhysicalId(1, 3),
                PhysicalId(2, 0), PhysicalId(2, 1), PhysicalId(2, 2), PhysicalId(2, 3),
            ]);

        bool robbed = false;
        RunRiggedSingleRoundAndVerify(
            SessionTestSupport.Content,
            robbingKongDeck,
            scriptedAction: (session, req) =>
            {
                PlayerState player = session.State.Players[req.Seat];

                if (req.Seat == 1 && req.Kind == RequestKind.RobbingKong && (req.Allowed & AllowedVerbs.Win) != 0)
                {
                    robbed = true;
                    return new GameCommand(1, 0, 1, CommandVerb.Win, 0, 0, req.DecisionId);
                }

                if (req.Seat == 0 && req.Kind == RequestKind.Pong && (req.Allowed & AllowedVerbs.Pong) != 0)
                {
                    return new GameCommand(1, 0, 0, CommandVerb.Pong, 0, 0, req.DecisionId);
                }

                if (req.Kind == RequestKind.Pong || req.Kind == RequestKind.Win)
                {
                    return new GameCommand(1, 0, req.Seat, CommandVerb.Pass, 0, 0, req.DecisionId);
                }

                if (req.Seat == 0 && (req.Allowed & AllowedVerbs.Kong) != 0 && HasPong(player, 0))
                {
                    int slot0 = FindSlotByType(player, 0);
                    if (slot0 >= 0)
                    {
                        return new GameCommand(1, 0, 0, CommandVerb.Kong, slot0, 0, req.DecisionId);
                    }
                }

                if (req.Seat == 2)
                {
                    int feed0 = FindSlotByType(player, 0);
                    if (feed0 >= 0)
                    {
                        return new GameCommand(1, 0, 2, CommandVerb.Discard, feed0, 0, req.DecisionId);
                    }
                }

                if (req.Seat == 1)
                {
                    return new GameCommand(1, 0, 1, CommandVerb.Discard, player.Hand.Count - 1, 0, req.DecisionId);
                }

                if (req.Seat == 0)
                {
                    for (int s = 0; s < player.Hand.Count; s++)
                    {
                        if (player.Hand[s].Type.Id != 0 && player.Hand[s].Type.Id != 31)
                        {
                            return new GameCommand(1, 0, 0, CommandVerb.Discard, s, 0, req.DecisionId);
                        }
                    }
                }

                return new GameCommand(1, 0, req.Seat, CommandVerb.Discard, FindFirstNonJokerSlot(player), 0, req.DecisionId);
            },
            assertRoundResult: res =>
            {
                Assert.True(robbed);
                Assert.Equal((byte)1, res.WinnerSeat);
                Assert.Equal(new short[] { -79, 79, 0, 0 }, res.ScoreDelta.ToArray());
                Assert.True((res.ActionType & ScoreActionType.ThirteenOrphans) != 0);
                Assert.True((res.ActionType & ScoreActionType.RobbingTheKong) != 0);
                Assert.True((res.ActionType & ScoreActionType.RobbingTheKongPayForEveryone) != 0);
                Assert.True((res.ActionType & ScoreActionType.FollowingTheBanker) != 0);
                Assert.Equal(
                    ScoreActionType.RobbingTheKong | ScoreActionType.ThirteenOrphans | ScoreActionType.FollowingTheBanker,
                    res.SeatActionTypes[1]);
                Assert.Equal(ScoreActionType.RobbingTheKongPayForEveryone, res.SeatActionTypes[0]);
            });
    }

    [Fact]
    public void C3_C4_FirstRoundFollowDiscard_TriggersOnce_AndBreaksOnMismatchOrPongOrRoundTwo()
    {
        // 1. 首轮四家连续打出 5条(typeId=22)，第二轮座 0 自摸（有鬼红中 +6/-2，4 张马牌均为 2万 映射座 1 不中座 0）
        //    预期总 delta = 跟庄[-3, 1, 1, 1] + 自摸[6, -2, -2, -2] = [3, -1, -1, -1]
        ushort[] seat0Waiting =
        [
            PhysicalId(0, 0), PhysicalId(1, 0), PhysicalId(2, 0),
            PhysicalId(3, 0), PhysicalId(4, 0), PhysicalId(5, 0),
            PhysicalId(6, 0), PhysicalId(7, 0), PhysicalId(8, 0),
            PhysicalId(9, 0), PhysicalId(9, 1), PhysicalId(9, 2),
            PhysicalId(10, 0),
        ];
        ushort[] triggerDeckFixed = AssembleDeck(
            seat0Hand: seat0Waiting,
            seat1Hand: [PhysicalId(22, 1)],
            seat2Hand: [PhysicalId(22, 2)],
            seat3Hand: [PhysicalId(22, 3)],
            wallHead:
            [
                PhysicalId(22, 0), // 0 座首摸 5条 并打出
                PhysicalId(12, 0), // 1 座摸
                PhysicalId(13, 0), // 2 座摸
                PhysicalId(14, 0), // 3 座摸
                PhysicalId(31, 0), // 0 座二轮摸红中鬼牌，自摸！
                PhysicalId(1, 1), PhysicalId(1, 2), PhysicalId(1, 3), PhysicalId(2, 1),
            ]);

        RunRiggedSingleRoundAndVerify(
            SessionTestSupport.Content,
            triggerDeckFixed,
            scriptedAction: (session, req) =>
            {
                PlayerState player = session.State.Players[req.Seat];
                if (req.Kind == RequestKind.Win && (req.Allowed & AllowedVerbs.Win) != 0)
                {
                    return new GameCommand(1, 0, req.Seat, CommandVerb.Win, 0, 0, req.DecisionId);
                }

                if (req.Kind == RequestKind.Pong)
                {
                    return new GameCommand(1, 0, req.Seat, CommandVerb.Pass, 0, 0, req.DecisionId);
                }

                int slot5Bamboo = FindSlotByType(player, 22);
                if (slot5Bamboo >= 0)
                {
                    return new GameCommand(1, 0, req.Seat, CommandVerb.Discard, slot5Bamboo, 0, req.DecisionId);
                }

                return new GameCommand(1, 0, req.Seat, CommandVerb.Discard, FindFirstNonJokerSlot(player), 0, req.DecisionId);
            },
            assertRoundResult: res =>
            {
                Assert.Equal((byte)0, res.WinnerSeat);
                Assert.Equal(new short[] { 3, -1, -1, -1 }, res.ScoreDelta.ToArray());
                Assert.Equal(ScoreActionType.FollowDiscard | ScoreActionType.SelfDrawn, res.ActionType);
                Assert.Equal(ScoreActionType.FollowDiscard | ScoreActionType.SelfDrawn, res.SeatActionTypes[0]);
            });

        // 2. 首轮有人打出不同牌种 -> 不触发 FollowDiscard
        ushort[] mismatchDeck = AssembleDeck(
            seat0Hand: seat0Waiting,
            seat1Hand: [PhysicalId(23, 0)], // 6条，打断跟庄
            seat2Hand: [PhysicalId(22, 2)],
            seat3Hand: [PhysicalId(22, 3)],
            wallHead:
            [
                PhysicalId(22, 0),
                PhysicalId(12, 0),
                PhysicalId(13, 0),
                PhysicalId(14, 0),
                PhysicalId(31, 0),
                PhysicalId(1, 1), PhysicalId(1, 2), PhysicalId(1, 3), PhysicalId(2, 1),
            ]);

        RunRiggedSingleRoundAndVerify(
            SessionTestSupport.Content,
            mismatchDeck,
            scriptedAction: (session, req) =>
            {
                PlayerState player = session.State.Players[req.Seat];
                if (req.Kind == RequestKind.Win && (req.Allowed & AllowedVerbs.Win) != 0)
                {
                    return new GameCommand(1, 0, req.Seat, CommandVerb.Win, 0, 0, req.DecisionId);
                }

                if (req.Kind == RequestKind.Pong)
                {
                    return new GameCommand(1, 0, req.Seat, CommandVerb.Pass, 0, 0, req.DecisionId);
                }

                if (req.Seat == 1)
                {
                    int slot6Bamboo = FindSlotByType(player, 23);
                    if (slot6Bamboo >= 0)
                    {
                        return new GameCommand(1, 0, 1, CommandVerb.Discard, slot6Bamboo, 0, req.DecisionId);
                    }
                }

                int slot5Bamboo = FindSlotByType(player, 22);
                if (slot5Bamboo >= 0)
                {
                    return new GameCommand(1, 0, req.Seat, CommandVerb.Discard, slot5Bamboo, 0, req.DecisionId);
                }

                return new GameCommand(1, 0, req.Seat, CommandVerb.Discard, FindFirstNonJokerSlot(player), 0, req.DecisionId);
            },
            assertRoundResult: res =>
            {
                Assert.Equal((byte)0, res.WinnerSeat);
                Assert.Equal(new short[] { 6, -2, -2, -2 }, res.ScoreDelta.ToArray());
                Assert.Equal(ScoreActionType.SelfDrawn, res.ActionType);
            });

        // 3. 首轮有人碰牌打断 -> 不触发 FollowDiscard
        ushort[] pongBreakDeck = AssembleDeck(
            seat0Hand: seat0Waiting,
            seat1Hand: [PhysicalId(22, 1), PhysicalId(22, 2)], // 碰掉 0 座的 5条
            seat2Hand: [PhysicalId(22, 3)],
            seat3Hand:
            [
                PhysicalId(11, 0), PhysicalId(14, 0), PhysicalId(16, 0),
                PhysicalId(18, 0), PhysicalId(20, 0), PhysicalId(23, 0), PhysicalId(25, 0),
                PhysicalId(27, 0), PhysicalId(28, 0), PhysicalId(29, 0), PhysicalId(30, 0),
                PhysicalId(32, 0), PhysicalId(33, 0),
            ],
            wallHead:
            [
                PhysicalId(22, 0), // 0 座首摸 5条 并打出 -> 1 座碰（不摸牌，直接弃）
                PhysicalId(12, 0), // 2 座摸
                PhysicalId(13, 0), // 3 座摸
                PhysicalId(31, 0), // 0 座二轮摸红中鬼牌，自摸！
                PhysicalId(1, 1), PhysicalId(1, 2), PhysicalId(1, 3), PhysicalId(2, 1),
            ]);

        bool ponged = false;
        RunRiggedSingleRoundAndVerify(
            SessionTestSupport.Content,
            pongBreakDeck,
            scriptedAction: (session, req) =>
            {
                PlayerState player = session.State.Players[req.Seat];
                if (req.Seat == 0 && req.Kind == RequestKind.Win && (req.Allowed & AllowedVerbs.Win) != 0)
                {
                    return new GameCommand(1, 0, 0, CommandVerb.Win, 0, 0, req.DecisionId);
                }

                if (req.Seat == 1 && req.Kind == RequestKind.Pong && (req.Allowed & AllowedVerbs.Pong) != 0)
                {
                    ponged = true;
                    return new GameCommand(1, 0, 1, CommandVerb.Pong, 0, 0, req.DecisionId);
                }

                if (req.Kind == RequestKind.Pong || req.Kind == RequestKind.Win)
                {
                    return new GameCommand(1, 0, req.Seat, CommandVerb.Pass, 0, 0, req.DecisionId);
                }

                int slot5Bamboo = FindSlotByType(player, 22);
                if (slot5Bamboo >= 0)
                {
                    return new GameCommand(1, 0, req.Seat, CommandVerb.Discard, slot5Bamboo, 0, req.DecisionId);
                }

                return new GameCommand(1, 0, req.Seat, CommandVerb.Discard, FindFirstNonJokerSlot(player), 0, req.DecisionId);
            },
            assertRoundResult: res =>
            {
                Assert.True(ponged);
                Assert.Equal((byte)0, res.WinnerSeat);
                Assert.Equal(ScoreActionType.None, res.ActionType & ScoreActionType.FollowDiscard);
            });

        // 4. 第二轮才四家同牌 -> 不触发 FollowDiscard（只算第一轮）
        ushort[] secondRoundDeck = AssembleDeck(
            seat0Hand: seat0Waiting,
            seat1Hand: [PhysicalId(21, 0), PhysicalId(22, 1)],
            seat2Hand: [PhysicalId(23, 0), PhysicalId(22, 2)],
            seat3Hand: [PhysicalId(24, 0), PhysicalId(22, 3)],
            wallHead:
            [
                PhysicalId(20, 0), // 0 座首轮摸 3条 并打出
                PhysicalId(12, 0),
                PhysicalId(13, 0),
                PhysicalId(14, 0),
                PhysicalId(22, 0), // 0 座第二轮摸 5条 并打出
                PhysicalId(12, 1),
                PhysicalId(13, 1),
                PhysicalId(14, 1),
                PhysicalId(31, 0), // 0 座第三轮摸红中鬼牌自摸
                PhysicalId(1, 1), PhysicalId(1, 2), PhysicalId(1, 3), PhysicalId(2, 1),
            ]);

        int[] turns = new int[4];
        RunRiggedSingleRoundAndVerify(
            SessionTestSupport.Content,
            secondRoundDeck,
            scriptedAction: (session, req) =>
            {
                PlayerState player = session.State.Players[req.Seat];
                if (req.Kind == RequestKind.Win && (req.Allowed & AllowedVerbs.Win) != 0)
                {
                    return new GameCommand(1, 0, req.Seat, CommandVerb.Win, 0, 0, req.DecisionId);
                }

                if (req.Kind == RequestKind.Pong)
                {
                    return new GameCommand(1, 0, req.Seat, CommandVerb.Pass, 0, 0, req.DecisionId);
                }

                int turn = turns[req.Seat]++;
                ushort targetType = turn == 0
                    ? (ushort)(req.Seat switch { 0 => 20, 1 => 21, 2 => 23, _ => 24 })
                    : (ushort)22;
                int slot = FindSlotByType(player, targetType);
                if (slot >= 0)
                {
                    return new GameCommand(1, 0, req.Seat, CommandVerb.Discard, slot, 0, req.DecisionId);
                }

                return new GameCommand(1, 0, req.Seat, CommandVerb.Discard, FindFirstNonJokerSlot(player), 0, req.DecisionId);
            },
            assertRoundResult: res =>
            {
                Assert.Equal((byte)0, res.WinnerSeat);
                Assert.Equal(ScoreActionType.None, res.ActionType & ScoreActionType.FollowDiscard);
            });
    }

    [Fact]
    public void C3_C4_JokerHorseTile_AlwaysHitsNonBankerWinner_AndNoJokerModeDoesNot()
    {
        // 非庄家（座 1）自摸（无鬼 +12/-4 + 跟庄 +1/-1），翻出 1 张鬼牌（红中 typeId=31）+ 3 张 3万（映射座 2）
        // 有鬼模式：红中直接算赢家座 1 中马（+3/-1），总 delta = [-5, 16, -5, -5]？核算：
        // 自摸无鬼：[-4, 12, -4, -4]；跟庄：[-1, +1, 0, 0]；中马 1 张：[-1, +3, -1, -1] => [-6, 16, -5, -5]
        ushort[] deck = AssembleDeck(
            seat0Hand: [PhysicalId(20, 0)],
            seat1Hand:
            [
                PhysicalId(0, 0), PhysicalId(1, 0), PhysicalId(2, 0),
                PhysicalId(3, 0), PhysicalId(4, 0), PhysicalId(5, 0),
                PhysicalId(6, 0), PhysicalId(7, 0), PhysicalId(8, 0),
                PhysicalId(9, 0), PhysicalId(9, 1), PhysicalId(9, 2),
                PhysicalId(10, 0),
            ],
            seat2Hand: [],
            seat3Hand: [],
            wallHead:
            [
                PhysicalId(21, 0), // 0 座首摸（打 3条）
                PhysicalId(10, 1), // 1 座摸 2筒，无鬼自摸！
                PhysicalId(31, 0), // 马 1：红中（鬼牌）
                PhysicalId(2, 1),  // 马 2：3万 -> 座 2
                PhysicalId(2, 2),  // 马 3：3万 -> 座 2
                PhysicalId(2, 3),  // 马 4：3万 -> 座 2
            ]);

        RunRiggedSingleRoundAndVerify(
            SessionTestSupport.Content,
            deck,
            scriptedAction: (session, req) =>
            {
                if (req.Kind == RequestKind.Win && (req.Allowed & AllowedVerbs.Win) != 0)
                {
                    return new GameCommand(1, 0, req.Seat, CommandVerb.Win, 0, 0, req.DecisionId);
                }

                if (req.Kind == RequestKind.Pong)
                {
                    return new GameCommand(1, 0, req.Seat, CommandVerb.Pass, 0, 0, req.DecisionId);
                }

                return new GameCommand(1, 0, req.Seat, CommandVerb.Discard, FindFirstNonJokerSlot(session.State.Players[req.Seat]), 0, req.DecisionId);
            },
            assertRoundResult: res =>
            {
                Assert.Equal((byte)1, res.WinnerSeat);
                Assert.Equal(new short[] { -6, 16, -5, -5 }, res.ScoreDelta.ToArray());
                Assert.True((res.ActionType & ScoreActionType.HorseWinner) != 0);
                Assert.True((res.SeatActionTypes[1] & ScoreActionType.HorseWinner) != 0);
            });

        // 无鬼模式：红中按普通牌 Rank=1 映射到庄家座 0，不自动中非庄家座 1；delta = [-5, 13, -4, -4]
        string tempDir = Path.Combine(Path.GetTempPath(), "mahjong-nojoker-horse-" + Guid.NewGuid().ToString("N"));
        try
        {
            Directory.CreateDirectory(Path.Combine(tempDir, "tables"));
            foreach (string name in new[] { "tiles.json", "suits.json", "skills.json" })
            {
                File.Copy(Path.Combine(Mahjong.Tests.Support.RepoPaths.ContentDirectory, name), Path.Combine(tempDir, name));
            }

            foreach (string file in Directory.GetFiles(Mahjong.Tests.Support.RepoPaths.TablesDirectory))
            {
                File.Copy(file, Path.Combine(tempDir, "tables", Path.GetFileName(file)));
            }

            const string rulesJson = """
                {
                  "version": 1,
                  "joker": { "mode": "None" },
                  "variants": {
                    "dealerStreakBonus": [0, 1, 2, 3],
                    "followingBanker": 1,
                    "horseBonus": 1,
                    "horseCount": 4,
                    "robbingKong": true,
                    "kongFlowerContract": true,
                    "twelveCardsContract": true
                  }
                }
                """;
            File.WriteAllText(Path.Combine(tempDir, "rules.json"), rulesJson);
            string[] relPaths =
            [
                "rules.json",
                "skills.json",
                "suits.json",
                "tables/ai_dictionary_dragon.bytes",
                "tables/ai_dictionary_normal.bytes",
                "tables/ai_dictionary_wind.bytes",
                "tables/dictionary_dragon.bytes",
                "tables/dictionary_normal.bytes",
                "tables/dictionary_wind.bytes",
                "tiles.json",
            ];
            Array.Sort(relPaths, StringComparer.Ordinal);
            var sb = new System.Text.StringBuilder("v1\n");
            var entries = new List<string>();
            foreach (string rel in relPaths)
            {
                byte[] bytes = File.ReadAllBytes(Path.Combine(tempDir, rel.Replace('/', Path.DirectorySeparatorChar)));
                string hex = Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(bytes));
                sb.Append(rel).Append('=').Append(hex).Append('\n');
                entries.Add($"    \"{rel}\": \"{hex}\"");
            }

            string contentHash = Convert.ToHexStringLower(
                System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(sb.ToString())));
            string manifest = "{\n  \"version\": 1,\n  \"files\": {\n"
                + string.Join(",\n", entries)
                + "\n  },\n  \"contentHash\": \"" + contentHash + "\"\n}\n";
            File.WriteAllText(Path.Combine(tempDir, "manifest.json"), manifest);
            ContentCatalog noJokerContent = ContentCatalog.Load(tempDir);

            RunRiggedSingleRoundAndVerify(
                noJokerContent,
                deck,
                scriptedAction: (session, req) =>
                {
                    if (req.Kind == RequestKind.Win && (req.Allowed & AllowedVerbs.Win) != 0)
                    {
                        return new GameCommand(1, 0, req.Seat, CommandVerb.Win, 0, 0, req.DecisionId);
                    }

                    if (req.Kind == RequestKind.Pong)
                    {
                        return new GameCommand(1, 0, req.Seat, CommandVerb.Pass, 0, 0, req.DecisionId);
                    }

                    return new GameCommand(1, 0, req.Seat, CommandVerb.Discard, FindFirstNonJokerSlot(session.State.Players[req.Seat]), 0, req.DecisionId);
                },
                assertRoundResult: res =>
                {
                    Assert.Equal((byte)1, res.WinnerSeat);
                    Assert.Equal(new short[] { -5, 13, -4, -4 }, res.ScoreDelta.ToArray());
                    Assert.Equal(ScoreActionType.None, res.ActionType & ScoreActionType.HorseWinner);
                });
        }
        finally
        {
            if (Directory.Exists(tempDir))
            {
                Directory.Delete(tempDir, recursive: true);
            }
        }
    }

    [Fact]
    public void C3_C4_DualPongExplicitSupplementKongSlot_And_ConcealedKong_SevenWayParity()
    {
        // 真实经发牌与碰牌构建双碰：
        // 0 座起手含 2万×2 (type 1) + 3万×2 (type 2) + 4万×4 (type 3，暗杠材料) + 5万×1 + 6万×1 + 7万×1 + 8万×1 + 9万×1；
        // 1 座起手含 2万×1 + 3万×1；2 座起手含 2万×1；3 座起手含 3万×1；
        // 流程：
        //   0 座出 5万 → 1 座出 2万 → 0 座碰 2万（形成碰 #1）→ 0 座出 6万 → 1 座出 3万 → 0 座碰 3万（形成碰 #2）
        //   → 0 座出 7万 → 1/2/3 座依次出牌，期间 0 座摸入 2万第4张、3万第4张与散牌 1筒；
        //   → 0 座显式提交 3万第4张的槽位执行补杠（验证显式 CommitSupplementAt，2万保持 Pong，3万升为 KongSupplement）
        //   → 补牌后再执行 4万 暗杠 → 补牌并继续正常对拍！
        ushort[] deck = BuildDualPongAndConcealedKongDeck();
        bool seat0SupplementDone = false;
        bool seat0ConcealedDone = false;
        int supplementSlotUsed = -1;

        RunRiggedMultiStepAndVerify(
            SessionTestSupport.Content,
            deck,
            scriptedAction: (session, req) =>
            {
                PlayerState player = session.State.Players[req.Seat];
                if (req.Kind == RequestKind.Pong && req.Seat == 0 && (req.Allowed & AllowedVerbs.Pong) != 0)
                {
                    return new GameCommand(1, 0, 0, CommandVerb.Pong, 0, 0, req.DecisionId);
                }

                if (req.Kind == RequestKind.Pong)
                {
                    return new GameCommand(1, 0, req.Seat, CommandVerb.Pass, 0, 0, req.DecisionId);
                }

                if (req.Kind == RequestKind.RobbingKong)
                {
                    return new GameCommand(1, 0, req.Seat, CommandVerb.Pass, 0, 0, req.DecisionId);
                }

                if (req.Kind == RequestKind.Win)
                {
                    return new GameCommand(1, 0, req.Seat, CommandVerb.Pass, 0, 0, req.DecisionId);
                }

                if (req.Seat == 0 && (req.Allowed & AllowedVerbs.Kong) != 0)
                {
                    // 当 0 座同时拥有 2万(type 1) 与 3万(type 2) 两个碰且手里同时持有两者的第 4 张时，显式补杠 3万(type 2)！
                    if (!seat0SupplementDone && HasPong(player, 1) && HasPong(player, 2))
                    {
                        int slotType1 = FindSlotByType(player, 1);
                        int slotType2 = FindSlotByType(player, 2);
                        if (slotType1 >= 0 && slotType2 >= 0)
                        {
                            seat0SupplementDone = true;
                            supplementSlotUsed = slotType2;
                            return new GameCommand(1, 0, 0, CommandVerb.Kong, slotType2, 0, req.DecisionId);
                        }
                    }

                    // 补杠完成后，用 4万(type 3) 四张执行暗杠
                    if (seat0SupplementDone && !seat0ConcealedDone)
                    {
                        int slotType3 = FindSlotByType(player, 3);
                        if (slotType3 >= 0)
                        {
                            seat0ConcealedDone = true;
                            return new GameCommand(1, 0, 0, CommandVerb.Kong, slotType3, 0, req.DecisionId);
                        }
                    }
                }

                // 1 座优先打 2万(type 1) 和 3万(type 2) 喂 0 座碰
                if (req.Seat == 1)
                {
                    int feed1 = FindSlotByType(player, 1);
                    if (feed1 >= 0)
                    {
                        return new GameCommand(1, 0, 1, CommandVerb.Discard, feed1, 0, req.DecisionId);
                    }

                    int feed2 = FindSlotByType(player, 2);
                    if (feed2 >= 0)
                    {
                        return new GameCommand(1, 0, 1, CommandVerb.Discard, feed2, 0, req.DecisionId);
                    }
                }

                // 0 座保留 2万/3万/4万，打其他散牌
                if (req.Seat == 0)
                {
                    for (int s = 0; s < player.Hand.Count; s++)
                    {
                        ushort t = player.Hand[s].Type.Id;
                        if (t != 1 && t != 2 && t != 3 && t != 33)
                        {
                            return new GameCommand(1, 0, 0, CommandVerb.Discard, s, 0, req.DecisionId);
                        }
                    }
                }

                return new GameCommand(1, 0, req.Seat, CommandVerb.Discard, FindFirstNonJokerSlot(player), 0, req.DecisionId);
            },
            stopCondition: session => seat0SupplementDone && seat0ConcealedDone && session.State.Players[0].Melds.Count == 3,
            assertFinal: (auth, _, _, verifiedResponses) =>
            {
                Assert.True(seat0SupplementDone);
                Assert.True(seat0ConcealedDone);
                Assert.True(supplementSlotUsed >= 0);

                PlayerState p0Auth = auth.State.Players[0];
                Assert.Contains(p0Auth.Melds, m => m.Kind == MeldKind.Pong && m.Tiles[0].Type.Id == 1);
                Assert.Contains(p0Auth.Melds, m => m.Kind == MeldKind.KongSupplement && m.Tiles[0].Type.Id == 2);
                Assert.Contains(p0Auth.Melds, m => m.Kind == MeldKind.KongConcealed && m.Tiles[0].Type.Id == 3);
                Assert.True(verifiedResponses > 0);
            });
    }

    [Fact]
    public void C3_C4_RobbingKongWin_SevenWayParity()
    {
        // 0 座碰 1万(type 0) 后摸到第 4 张 1万 发起补杠；1 座听 1万 立即抢杠胡！
        ushort[] deck = BuildRobbingKongDeck();
        bool robbed = false;

        RunRiggedSingleRoundAndVerify(
            SessionTestSupport.Content,
            deck,
            scriptedAction: (session, req) =>
            {
                PlayerState player = session.State.Players[req.Seat];
                if (req.Kind == RequestKind.RobbingKong && req.Seat == 1 && (req.Allowed & AllowedVerbs.Win) != 0)
                {
                    robbed = true;
                    return new GameCommand(1, 0, 1, CommandVerb.Win, 0, 0, req.DecisionId);
                }

                if (req.Kind == RequestKind.Pong && req.Seat == 0 && (req.Allowed & AllowedVerbs.Pong) != 0)
                {
                    return new GameCommand(1, 0, 0, CommandVerb.Pong, 0, 0, req.DecisionId);
                }

                if (req.Kind == RequestKind.Pong)
                {
                    return new GameCommand(1, 0, req.Seat, CommandVerb.Pass, 0, 0, req.DecisionId);
                }

                if (req.Kind == RequestKind.Win)
                {
                    return new GameCommand(1, 0, req.Seat, CommandVerb.Pass, 0, 0, req.DecisionId);
                }

                if (req.Seat == 0 && (req.Allowed & AllowedVerbs.Kong) != 0 && HasPong(player, 0))
                {
                    int slot0 = FindSlotByType(player, 0);
                    if (slot0 >= 0)
                    {
                        return new GameCommand(1, 0, 0, CommandVerb.Kong, slot0, 0, req.DecisionId);
                    }
                }

                // 2 座喂 1万 给 0 座碰（避开 1 座的听牌手牌）
                if (req.Seat == 2)
                {
                    int feed0 = FindSlotByType(player, 0);
                    if (feed0 >= 0)
                    {
                        return new GameCommand(1, 0, 2, CommandVerb.Discard, feed0, 0, req.DecisionId);
                    }
                }

                // 1 座保持听牌手牌不动，打出刚摸进来的最后一张牌
                if (req.Seat == 1)
                {
                    return new GameCommand(1, 0, 1, CommandVerb.Discard, player.Hand.Count - 1, 0, req.DecisionId);
                }

                // 0 座保留 1万(type 0)
                if (req.Seat == 0)
                {
                    for (int s = 0; s < player.Hand.Count; s++)
                    {
                        if (player.Hand[s].Type.Id != 0 && player.Hand[s].Type.Id != 33)
                        {
                            return new GameCommand(1, 0, 0, CommandVerb.Discard, s, 0, req.DecisionId);
                        }
                    }
                }

                return new GameCommand(1, 0, req.Seat, CommandVerb.Discard, FindFirstNonJokerSlot(player), 0, req.DecisionId);
            },
            assertRoundResult: res =>
            {
                Assert.True(robbed);
                Assert.Equal((byte)1, res.WinnerSeat);
                Assert.True((res.ActionType & (ScoreActionType.RobbingTheKong | ScoreActionType.RobbingTheKongPayForEveryone)) != 0);
                // 非庄赢 → 跟庄
                Assert.True((res.ActionType & ScoreActionType.FollowingTheBanker) != 0);
            });
    }

    [Fact]
    public void C3_C4_ExposedKong_KongUpFlowerContract_SevenWayParity()
    {
        // 0 座打 1万(type 0)，1 座明杠 1万，从牌墙尾部补牌后正好自摸 → 触发杠上开花承包（0 座包赔）！
        ushort[] deck = BuildKongUpFlowerContractDeck();

        RunRiggedSingleRoundAndVerify(
            SessionTestSupport.Content,
            deck,
            scriptedAction: (session, req) =>
            {
                PlayerState player = session.State.Players[req.Seat];
                if (req.Kind == RequestKind.Pong && req.Seat == 1 && (req.Allowed & AllowedVerbs.Kong) != 0)
                {
                    return new GameCommand(1, 0, 1, CommandVerb.Kong, 0, 0, req.DecisionId);
                }

                if (req.Kind == RequestKind.Pong)
                {
                    return new GameCommand(1, 0, req.Seat, CommandVerb.Pass, 0, 0, req.DecisionId);
                }

                if (req.Kind == RequestKind.Win && req.Seat == 1 && (req.Allowed & AllowedVerbs.Win) != 0)
                {
                    return new GameCommand(1, 0, 1, CommandVerb.Win, 0, 0, req.DecisionId);
                }

                if (req.Seat == 0)
                {
                    int feed0 = FindSlotByType(player, 0);
                    if (feed0 >= 0)
                    {
                        return new GameCommand(1, 0, 0, CommandVerb.Discard, feed0, 0, req.DecisionId);
                    }
                }

                return new GameCommand(1, 0, req.Seat, CommandVerb.Discard, FindFirstNonJokerSlot(player), 0, req.DecisionId);
            },
            assertRoundResult: res =>
            {
                Assert.Equal((byte)1, res.WinnerSeat);
                Assert.True((res.ActionType & ScoreActionType.KongUpFlowerPayForEveryone) != 0);
            });
    }

    [Fact]
    public void C3_C4_TwelveCardsContract_SevenWayParity()
    {
        // 0 座依次碰 1万/2万/3万/4万（共 4 副明副露，第 4 副来自 1 座）后摸单吊 5万 自摸 → 触发 12 张承包！
        ushort[] deck = BuildTwelveCardsContractDeck();

        RunRiggedSingleRoundAndVerify(
            SessionTestSupport.Content,
            deck,
            scriptedAction: (session, req) =>
            {
                PlayerState player = session.State.Players[req.Seat];
                if (req.Kind == RequestKind.Win && req.Seat == 0 && (req.Allowed & AllowedVerbs.Win) != 0)
                {
                    return new GameCommand(1, 0, 0, CommandVerb.Win, 0, 0, req.DecisionId);
                }

                if (req.Kind == RequestKind.Pong && req.Seat == 0 && (req.Allowed & AllowedVerbs.Pong) != 0)
                {
                    return new GameCommand(1, 0, 0, CommandVerb.Pong, 0, 0, req.DecisionId);
                }

                if (req.Kind == RequestKind.Pong)
                {
                    return new GameCommand(1, 0, req.Seat, CommandVerb.Pass, 0, 0, req.DecisionId);
                }

                // 1 座依次喂 1万(0), 2万(1), 3万(2), 4万(3) 给 0 座碰（已碰过的牌种不再喂）
                if (req.Seat == 1)
                {
                    PlayerState seat0 = session.State.Players[0];
                    for (ushort typeId = 0; typeId <= 3; typeId++)
                    {
                        if (HasPong(seat0, typeId))
                        {
                            continue;
                        }

                        int feed = FindSlotByType(player, typeId);
                        if (feed >= 0)
                        {
                            return new GameCommand(1, 0, 1, CommandVerb.Discard, feed, 0, req.DecisionId);
                        }
                    }
                }

                // 0 座保留 0..4 (1-5万)
                if (req.Seat == 0)
                {
                    for (int s = 0; s < player.Hand.Count; s++)
                    {
                        if (player.Hand[s].Type.Id > 4 && player.Hand[s].Type.Id != 33)
                        {
                            return new GameCommand(1, 0, 0, CommandVerb.Discard, s, 0, req.DecisionId);
                        }
                    }
                }

                return new GameCommand(1, 0, req.Seat, CommandVerb.Discard, FindFirstNonJokerSlot(player), 0, req.DecisionId);
            },
            assertRoundResult: res =>
            {
                Assert.Equal((byte)0, res.WinnerSeat);
                Assert.True((res.ActionType & ScoreActionType.TwelveCardsConceded) != 0);
            });
    }

    [Fact]
    public void C3_C4_DrawRound_And_TimeoutAutoDiscard_And_SeatControlSync_SevenWayParity()
    {
        // 全桌永不胡不碰不杠，0 座由超时自动出牌（TurnTimeoutTicks=5），中途触发 1 座 Grace → Bot → Online 托管同步，直至牌墙耗尽流局！
        SessionConfig config = new(HumanSeat: null, BotCount: 4, TickRate: 10, TurnTimeoutTicks: 5, ResponseTimeoutTicks: 5, GraceTicks: 4);
        GameSession? authRef = null;
        IPlayerProxy[] proxies = new IPlayerProxy[4];
        for (byte seat = 0; seat < 4; seat++)
        {
            byte capturedSeat = seat;
            proxies[seat] = new IsomorphicProxyTestAdapter(
                seat,
                () => authRef is null ? 0 : authRef.CurrentStepTick,
                req =>
                {
                    // 0 座故意返回 null 触发权威超时自动出牌！
                    if (capturedSeat == 0 && req.Kind == RequestKind.Discard)
                    {
                        return null;
                    }

                    if (req.Kind is RequestKind.Pong or RequestKind.RobbingKong or RequestKind.Win)
                    {
                        return new GameCommand(1, 0, capturedSeat, CommandVerb.Pass, 0, 0, req.DecisionId);
                    }

                    return new GameCommand(1, 0, capturedSeat, CommandVerb.Discard, FindFirstNonJokerSlot(authRef!.State.Players[capturedSeat]), 0, req.DecisionId);
                });
        }

        // 用 HumanSeats={0,1} 便于在 1 座演示 Online → Grace → Bot → Online 托管同步。
        SessionConfig seatConfig = new(
            HumanSeat: null,
            BotCount: 2,
            TickRate: 10,
            TurnTimeoutTicks: 5,
            ResponseTimeoutTicks: 5,
            GraceTicks: 4,
            HumanSeats: new HashSet<byte> { 0, 1 });

        var harness = new SevenWayParityHarness(SessionTestSupport.Content, _fixture.Catalog, seed: 77, config: seatConfig, authorityProxies: proxies);
        authRef = harness.Authority;
        harness.StartAll();

        bool graceTriggered = false;
        bool botVerified = false;
        bool resumed = false;

        int steps = 0;
        while (harness.Authority.RoundResults.Count == 0)
        {
            Assert.True(++steps <= 5000, "流局场景未在预期 tick 内结束第 1 局。");
            harness.StepAndVerify();

            if (!graceTriggered && harness.Authority.CurrentDecisionId >= 4)
            {
                graceTriggered = true;
                harness.Authority.SetSeatOffline(1, graceTicks: 4);
            }
            else if (graceTriggered && !botVerified && harness.Authority.GetSeatState(1) == SeatState.Bot)
            {
                botVerified = true;
                harness.SyncAllMirrors();
                for (byte s = 0; s < 4; s++)
                {
                    Assert.Equal(SeatState.Bot, harness.SeatMirrors[s].GetSeatState(1));
                }

                Assert.Equal(SeatState.Bot, harness.SpectatorMirror.GetSeatState(1));
                Assert.Equal(SeatState.Bot, harness.PanoramaMirror.GetSeatState(1));
            }
            else if (botVerified && !resumed && harness.Authority.CurrentDecisionId >= 12)
            {
                resumed = true;
                harness.Authority.ResumeSeat(1);
            }
        }

        harness.AssertSevenWayParity();
        RoundResult round1 = harness.Authority.RoundResults[0];
        Assert.Equal(RoundResult.NoWinnerSeat, round1.WinnerSeat);
        Assert.True(botVerified);
        Assert.True(resumed);
        Assert.Equal(SeatState.Online, harness.PanoramaMirror.GetSeatState(1));
    }

    // ------------------------------------------------------------------ 辅助方法与定牌牌堆构造

    private void RunRiggedSingleRoundAndVerify(
        ContentCatalog content,
        ushort[] deck,
        Func<GameSession, LegacyRequestView, GameCommand?> scriptedAction,
        Action<RoundResult> assertRoundResult) =>
        RunRiggedMultiStepAndVerify(
            content,
            [deck],
            scriptedAction,
            stopCondition: s => s.RoundResults.Count >= 1,
            assertFinal: (auth, _, _, _) => assertRoundResult(auth.RoundResults[0]));

    private void RunRiggedMultiStepAndVerify(
        ContentCatalog content,
        ushort[] deck,
        Func<GameSession, LegacyRequestView, GameCommand?> scriptedAction,
        Func<GameSession, bool> stopCondition,
        Action<GameSession, GameSession[], GameSession, int> assertFinal) =>
        RunRiggedMultiStepAndVerify(content, [deck], scriptedAction, stopCondition, assertFinal);

    private void RunRiggedMultiStepAndVerify(
        ContentCatalog content,
        ushort[][] decks,
        Func<GameSession, LegacyRequestView, GameCommand?> scriptedAction,
        Func<GameSession, bool> stopCondition,
        Action<GameSession, GameSession[], GameSession, int> assertFinal)
    {
        SessionConfig config = new(HumanSeat: null, BotCount: 4, TickRate: 10);
        var wins = new WinChecker(_fixture.Catalog);
        var rng = new RiggedDeckRandomSource(bankerSeat: 0, decks);
        var hub = new SyncStreamHub();
        var authChannel = new AuthoritySyncChannel(hub);
        var authTrace = new RecordingDecisionTrace();

        GameSession? authRef = null;
        IPlayerProxy[] proxies = new IPlayerProxy[4];
        for (byte seat = 0; seat < 4; seat++)
        {
            proxies[seat] = new IsomorphicProxyTestAdapter(
                seat,
                () => authRef is null ? 0 : authRef.CurrentStepTick,
                req => scriptedAction(authRef!, req));
        }

        var authority = new GameSession(
            config,
            content,
            wins,
            rng,
            authChannel,
            proxies,
            streamHub: hub,
            traceRecorder: authTrace);
        authRef = authority;

        var seatChannels = new MirrorSyncChannel[4];
        var seatMirrors = new GameSession[4];
        var seatTraces = new RecordingDecisionTrace[4];
        var seatLocalProxies = new LocalUiPlayerProxy[4];
        var mirrorResponsePromptMasks = new Dictionary<long, byte>();
        var checkedResponseIds = new HashSet<long>();

        for (byte seat = 0; seat < 4; seat++)
        {
            seatChannels[seat] = new MirrorSyncChannel(SyncStreamViewer.ForSeat(seat));
            seatTraces[seat] = new RecordingDecisionTrace();
            seatMirrors[seat] = LocalSessionFactory.CreateMirror(
                config, content, _fixture.Catalog, seatChannels[seat], traceRecorder: seatTraces[seat]);
            seatLocalProxies[seat] = (LocalUiPlayerProxy)seatMirrors[seat].GetActiveProxy(seat);
            byte captured = seat;
            seatLocalProxies[seat].PromptOpened += (ctx, _) =>
            {
                if (ctx.Kind is DecisionKind.DiscardResponse or DecisionKind.RobbingKongResponse)
                {
                    mirrorResponsePromptMasks.TryGetValue(ctx.DecisionId, out byte mask);
                    mirrorResponsePromptMasks[ctx.DecisionId] = (byte)(mask | (1 << captured));
                }
            };
        }

        var specChannel = new MirrorSyncChannel(SyncStreamViewer.Spectator);
        var specTrace = new RecordingDecisionTrace();
        var specMirror = LocalSessionFactory.CreateMirror(config, content, _fixture.Catalog, specChannel, traceRecorder: specTrace);

        var panoChannel = new MirrorSyncChannel(SyncStreamViewer.Panorama);
        var panoTrace = new RecordingDecisionTrace();
        var panoMirror = LocalSessionFactory.CreateMirror(config, content, _fixture.Catalog, panoChannel, traceRecorder: panoTrace);

        authority.Start();
        for (byte s = 0; s < 4; s++)
        {
            seatMirrors[s].Start();
        }

        specMirror.Start();
        panoMirror.Start();

        TileType joker = ResolveJoker(content);
        long authTick = 0;
        long mirrorTick = 0;
        int steps = 0;
        int verifiedResponsePoints = 0;

        while (!stopCondition(authority))
        {
            Assert.True(++steps <= 3000, "定向变体场景超过 3000 tick 未达成停止条件。");
            int traceBefore = authTrace.Entries.Count;
            authority.Step(++authTick);

            for (byte s = 0; s < 4; s++)
            {
                PullAndDrain(seatMirrors[s], seatChannels[s], hub.ForSeat(s), ref mirrorTick);
            }

            PullAndDrain(specMirror, specChannel, hub.ForSpectator(), ref mirrorTick);
            PullAndDrain(panoMirror, panoChannel, hub.ForPanorama(), ref mirrorTick);

            if (authority.ActiveDecision is DecisionContext active
                && active.Kind is DecisionKind.DiscardResponse or DecisionKind.RobbingKongResponse
                && checkedResponseIds.Add(active.DecisionId))
            {
                AssertCandidateParity(authority, seatMirrors, seatLocalProxies, wins, joker, active);
                verifiedResponsePoints++;
            }

            if (authTrace.Entries.Count > traceBefore)
            {
                for (int i = traceBefore; i < authTrace.Entries.Count; i++)
                {
                    DecisionTraceEntry entry = authTrace.Entries[i];
                    if (entry.Kind is DecisionKind.DiscardResponse or DecisionKind.RobbingKongResponse
                        && checkedResponseIds.Add(entry.DecisionId))
                    {
                        Assert.Equal((byte)0, mirrorResponsePromptMasks.GetValueOrDefault(entry.DecisionId));
                        verifiedResponsePoints++;
                    }
                }

                AssertAllSevenEqual(authority, authTrace, seatMirrors, seatTraces, specMirror, specTrace, panoMirror, panoTrace);
            }
        }

        AssertAllSevenEqual(authority, authTrace, seatMirrors, seatTraces, specMirror, specTrace, panoMirror, panoTrace);
        assertFinal(authority, seatMirrors, panoMirror, verifiedResponsePoints);
    }

    private static void PullAndDrain(GameSession mirror, MirrorSyncChannel channel, ISyncStream stream, ref long mirrorTick)
    {
        channel.PullFrom(stream);
        int guard = 0;
        while (channel.PendingCount > 0 || channel.PendingSeatControlCount > 0)
        {
            Assert.True(++guard <= 100);
            mirror.Step(++mirrorTick);
        }
    }

    private static void AssertAllSevenEqual(
        GameSession authority,
        RecordingDecisionTrace authTrace,
        GameSession[] seatMirrors,
        RecordingDecisionTrace[] seatTraces,
        GameSession specMirror,
        RecordingDecisionTrace specTrace,
        GameSession panoMirror,
        RecordingDecisionTrace panoTrace)
    {
        for (byte s = 0; s < 4; s++)
        {
            Assert.Equal(StateHash.ComputePublicView(authority.State, s), StateHash.ComputePublicView(seatMirrors[s].State, s));
            SevenWayParityHarness.AssertTraceEqual(authTrace.Entries, seatTraces[s].Entries);
        }

        SevenWayParityHarness.AssertSpectatorPublicStateEqual(authority.State, specMirror.State);
        SevenWayParityHarness.AssertTraceEqual(authTrace.Entries, specTrace.Entries);

        Assert.Equal(StateHash.ComputePublicView(authority.State, ZoneId.PublicSeat), StateHash.ComputePublicView(panoMirror.State, ZoneId.PublicSeat));
        SevenWayParityHarness.AssertTraceEqual(authTrace.Entries, panoTrace.Entries);
    }

    private static void AssertCandidateParity(
        GameSession authority,
        GameSession[] seatMirrors,
        LocalUiPlayerProxy[] seatLocalProxies,
        IWinChecker wins,
        TileType joker,
        DecisionContext active)
    {
        Tile target = active.TargetTile!.Value;
        byte actorSeat = authority.State.CurrentSeat;
        byte authMask = 0;
        byte mirrorMask = 0;
        byte promptMask = 0;

        for (byte seat = 0; seat < 4; seat++)
        {
            if (seat == actorSeat)
            {
                continue;
            }

            if (CanRespond(authority.State, authority.Verifier, wins, joker, seat, active.Kind, target))
            {
                authMask |= (byte)(1 << seat);
            }

            if (CanRespond(seatMirrors[seat].State, seatMirrors[seat].Verifier, wins, joker, seat, active.Kind, target))
            {
                mirrorMask |= (byte)(1 << seat);
            }

            if (seatLocalProxies[seat].IsPromptOpen)
            {
                promptMask |= (byte)(1 << seat);
            }
        }

        Assert.Equal(authMask, mirrorMask);
        Assert.Equal(authMask, promptMask);
    }

    private static bool CanRespond(
        GameState state,
        ICardAndSkillVerifier verifier,
        IWinChecker wins,
        TileType joker,
        byte seat,
        DecisionKind kind,
        Tile target)
    {
        PlayerState player = state.Players[seat];
        if (kind == DecisionKind.DiscardResponse)
        {
            return verifier.Verify(state, player, SkillId.Pong, null, target)
                || verifier.Verify(state, player, SkillId.Kong, null, target);
        }

        IReadOnlyList<Tile> hand = player.Hand.Items;
        Tile[] combined = new Tile[hand.Count + 1];
        for (int i = 0; i < hand.Count; i++)
        {
            combined[i] = hand[i];
        }

        combined[hand.Count] = target;
        return wins.IsThirteenOrphans(combined, joker)
            || wins.IsSevenPairs(combined, joker)
            || wins.IsWin(combined, player.Melds, joker);
    }

    private IPlayerProxy[] BuildAuthorityProxiesWithCustomSeat0(SessionConfig config, ContentCatalog content, IPlayerProxy seat0)
    {
        var wins = new WinChecker(_fixture.Catalog);
        TileType joker = ResolveJoker(content);
        var verifier = new CardAndSkillVerifier(wins, joker);
        return
        [
            seat0,
            new BotPlayerProxy(1, wins, verifier, config.TickRate, () => 0, joker),
            new BotPlayerProxy(2, wins, verifier, config.TickRate, () => 0, joker),
            new BotPlayerProxy(3, wins, verifier, config.TickRate, () => 0, joker),
        ];
    }

    private static TileType ResolveJoker(ContentCatalog content) =>
        content.Joker.Mode == JokerMode.FixedType && content.Joker.Type.HasValue
            ? content.Joker.Type.GetValueOrDefault()
            : default;

    private static bool HasPong(PlayerState player, ushort typeId)
    {
        foreach (Meld meld in player.Melds)
        {
            if (meld.Kind == MeldKind.Pong && meld.Tiles[0].Type.Id == typeId)
            {
                return true;
            }
        }

        return false;
    }

    private static int FindSlotByType(PlayerState player, ushort typeId)
    {
        for (int s = 0; s < player.Hand.Count; s++)
        {
            if (player.Hand[s].Type.Id == typeId)
            {
                return s;
            }
        }

        return -1;
    }

    private static int FindFirstNonJokerSlot(PlayerState player)
    {
        ushort jokerTypeId = ResolveJoker(SessionTestSupport.Content).Id;
        for (int s = 0; s < player.Hand.Count; s++)
        {
            if (player.Hand[s].Type.Id != jokerTypeId)
            {
                return s;
            }
        }

        return 0;
    }

    private static ushort PhysicalId(ushort typeId, int copyIndex) => (ushort)((typeId * 4) + copyIndex + 1);

    private static ushort[] AssembleDeck(
        ushort[] seat0Hand,
        ushort[] seat1Hand,
        ushort[] seat2Hand,
        ushort[] seat3Hand,
        ushort[] wallHead,
        ushort[]? wallTail = null)
    {
        // Deal 发牌顺序：0..12 给座 0，13..25 给座 1，26..38 给座 2，39..51 给座 3，52..135 留在牌墙（52 是墙头，135 是墙尾）。
        ushort[] deck = new ushort[136];
        var used = new HashSet<ushort>();

        void Place(int index, ushort id)
        {
            Assert.True(used.Add(id), $"定牌牌堆出现重复物理牌 id={id}。");
            deck[index] = id;
        }

        for (int i = 0; i < seat0Hand.Length; i++) Place(i, seat0Hand[i]);
        for (int i = 0; i < seat1Hand.Length; i++) Place(13 + i, seat1Hand[i]);
        for (int i = 0; i < seat2Hand.Length; i++) Place(26 + i, seat2Hand[i]);
        for (int i = 0; i < seat3Hand.Length; i++) Place(39 + i, seat3Hand[i]);
        for (int i = 0; i < wallHead.Length; i++) Place(52 + i, wallHead[i]);

        if (wallTail is not null)
        {
            // wallTail[0] 放牌墙最末尾（135），最先被 DrawFromTail 摸走
            for (int i = 0; i < wallTail.Length; i++)
            {
                Place(135 - i, wallTail[i]);
            }
        }

        ushort nextUnused = 1;
        for (int i = 0; i < 136; i++)
        {
            if (deck[i] != 0)
            {
                continue;
            }

            while (used.Contains(nextUnused))
            {
                nextUnused++;
            }

            Place(i, nextUnused);
        }

        return deck;
    }

    private static ushort[] BuildSelfDrawnDeck(bool withJoker, bool sevenPairs, bool horseMatchesBanker)
    {
        ushort[] seat0;
        ushort drawTile;
        if (sevenPairs)
        {
            seat0 =
            [
                PhysicalId(0, 0), PhysicalId(0, 1),
                PhysicalId(1, 0), PhysicalId(1, 1),
                PhysicalId(2, 0), PhysicalId(2, 1),
                PhysicalId(3, 0), PhysicalId(3, 1),
                PhysicalId(4, 0), PhysicalId(4, 1),
                PhysicalId(5, 0), PhysicalId(5, 1),
                PhysicalId(6, 0),
            ];
            drawTile = PhysicalId(6, 1);
        }
        else if (withJoker)
        {
            // 1-2-3万, 4-5-6万, 7-8-9万, 1-1-1筒, 2筒 + 鬼牌（红中）
            ushort jokerTypeId = ResolveJoker(SessionTestSupport.Content).Id;
            seat0 =
            [
                PhysicalId(0, 0), PhysicalId(1, 0), PhysicalId(2, 0),
                PhysicalId(3, 0), PhysicalId(4, 0), PhysicalId(5, 0),
                PhysicalId(6, 0), PhysicalId(7, 0), PhysicalId(8, 0),
                PhysicalId(9, 0), PhysicalId(9, 1), PhysicalId(9, 2),
                PhysicalId(10, 0),
            ];
            drawTile = PhysicalId(jokerTypeId, 0);
        }
        else
        {
            seat0 =
            [
                PhysicalId(0, 0), PhysicalId(1, 0), PhysicalId(2, 0),
                PhysicalId(3, 0), PhysicalId(4, 0), PhysicalId(5, 0),
                PhysicalId(6, 0), PhysicalId(7, 0), PhysicalId(8, 0),
                PhysicalId(9, 0), PhysicalId(9, 1), PhysicalId(9, 2),
                PhysicalId(10, 0),
            ];
            drawTile = PhysicalId(10, 1);
        }

        // 中马牌在 wallHead[1]（wallHead[0] 被庄家首回合摸走），id % 4 == 0 则中 0 座
        ushort horseTile = horseMatchesBanker ? PhysicalId(20, 3) : PhysicalId(20, 0); // 20*4+3+1 = 84 (%4==0) vs 81 (%4==1)
        return AssembleDeck(seat0, [], [], [], [drawTile, horseTile]);
    }

    private static ushort[] BuildDualPongAndConcealedKongDeck()
    {
        // 0 座：2万×2, 3万×2, 4万×4(暗杠), 5万, 6万, 7万, 8万, 9万
        ushort[] seat0 =
        [
            PhysicalId(1, 0), PhysicalId(1, 1),
            PhysicalId(2, 0), PhysicalId(2, 1),
            PhysicalId(3, 0), PhysicalId(3, 1), PhysicalId(3, 2), PhysicalId(3, 3),
            PhysicalId(4, 0), PhysicalId(5, 0), PhysicalId(6, 0), PhysicalId(7, 0), PhysicalId(8, 0),
        ];
        // 1 座：2万#2, 3万#2（依次打给 0 座碰）
        ushort[] seat1 = [PhysicalId(1, 2), PhysicalId(2, 2)];
        // 墙头：
        // [0] 0座首摸 -> 2万#3（第 4 张，提前握在手里）
        // [1] 1座摸 -> 散牌 1筒#0
        // [2] 1座摸（在 0 座第一次碰后）-> 散牌 2筒#0
        // [3] 1座摸（在 0 座第二次碰后）-> 散牌 3筒#0
        // [4] 2座摸 -> 散牌 4筒#0
        // [5] 3座摸 -> 散牌 5筒#0
        // [6] 0座摸 -> 3万#3（第 4 张，现在 0 座手里同时有 2万#3 与 3万#3 且双碰！）
        ushort[] wallHead =
        [
            PhysicalId(1, 3),
            PhysicalId(9, 0),
            PhysicalId(10, 0),
            PhysicalId(11, 0),
            PhysicalId(12, 0),
            PhysicalId(13, 0),
            PhysicalId(2, 3),
        ];
        ushort[] wallTail = [PhysicalId(14, 0), PhysicalId(15, 0)];
        return AssembleDeck(seat0, seat1, [], [], wallHead, wallTail);
    }

    private static ushort[] BuildRobbingKongDeck()
    {
        // 0 座起手 1万×2 + 杂牌，2 座起手含 1万#2，墙头含 1万#3 给 0 座摸入补杠；
        // 1 座起手听 1万：2-3万, 4-5-6万, 7-8-9万, 2-3-4筒, 5-5筒（13 张，加 1万 即胡！）
        ushort[] seat0 = [PhysicalId(0, 0), PhysicalId(0, 1)];
        ushort[] seat1 =
        [
            PhysicalId(1, 0), PhysicalId(2, 0),
            PhysicalId(3, 0), PhysicalId(4, 0), PhysicalId(5, 0),
            PhysicalId(6, 0), PhysicalId(7, 0), PhysicalId(8, 0),
            PhysicalId(10, 0), PhysicalId(11, 0), PhysicalId(12, 0),
            PhysicalId(13, 0), PhysicalId(13, 1),
        ];
        ushort[] seat2 = [PhysicalId(0, 2)];
        // wallHead: [0] 0座首摸 -> 1万#3 (握在手里等碰完 2 座的 1万#2 后补杠！)
        // [1] 1座摸 -> 1条#0 (1座直接打出)
        // [2] 2座摸 -> 2条#0 (2座打出 1万#2 → 0座碰 → 0座补杠 1万#3 → 1座抢杠胡！)
        // Wait: 0座碰 2座的 1万#2 后，0座必须先打一张（碰后不摸牌、不能当拍杠），再转一圈回 0 座摸牌后补杠！
        ushort[] wallHead =
        [
            PhysicalId(0, 3),
            PhysicalId(18, 0),
            PhysicalId(19, 0),
            PhysicalId(20, 0),
            PhysicalId(21, 0),
            PhysicalId(22, 0),
            PhysicalId(23, 0),
        ];
        return AssembleDeck(seat0, seat1, seat2, [], wallHead);
    }

    private static ushort[] BuildKongUpFlowerContractDeck()
    {
        // 0 座起手有 1万#0 并首回合打出；
        // 1 座起手：1万×3（明杠 0 座的 1万#0）+ 2-3-4万 + 5-6-7万 + 2-3-4筒 + 8筒#0（共 13 张）；
        // 牌墙尾第 1 张为 8筒#1 → 1 座明杠补牌直接自摸 → 杠上开花承包（0 座包赔）！
        ushort[] seat0 = [PhysicalId(0, 0)];
        ushort[] seat1 =
        [
            PhysicalId(0, 1), PhysicalId(0, 2), PhysicalId(0, 3),
            PhysicalId(1, 0), PhysicalId(2, 0), PhysicalId(3, 0),
            PhysicalId(4, 0), PhysicalId(5, 0), PhysicalId(6, 0),
            PhysicalId(10, 0), PhysicalId(11, 0), PhysicalId(12, 0),
            PhysicalId(16, 0),
        ];
        ushort[] wallHead = [PhysicalId(18, 0)];
        ushort[] wallTail = [PhysicalId(16, 1)];
        return AssembleDeck(seat0, seat1, [], [], wallHead, wallTail);
    }

    private static ushort[] BuildTwelveCardsContractDeck()
    {
        // 0 座起手：1万×2, 2万×2, 3万×2, 4万×2, 5万×1 + 4张杂牌
        ushort[] seat0 =
        [
            PhysicalId(0, 0), PhysicalId(0, 1),
            PhysicalId(1, 0), PhysicalId(1, 1),
            PhysicalId(2, 0), PhysicalId(2, 1),
            PhysicalId(3, 0), PhysicalId(3, 1),
            PhysicalId(4, 0),
            PhysicalId(20, 0), PhysicalId(21, 0), PhysicalId(22, 0), PhysicalId(23, 0),
        ];
        // 1 座起手：1万#2, 2万#2, 3万#2, 4万#2（依次打给 0 座碰满 4 副明副露）+ 9 张无关牌
        ushort[] seat1 =
        [
            PhysicalId(0, 2), PhysicalId(1, 2), PhysicalId(2, 2), PhysicalId(3, 2),
            PhysicalId(10, 0), PhysicalId(11, 0), PhysicalId(12, 0), PhysicalId(13, 0), PhysicalId(14, 0),
            PhysicalId(15, 0), PhysicalId(16, 0), PhysicalId(17, 0), PhysicalId(18, 0),
        ];
        // 4 碰结束后，1/2/3 座各摸打一张，轮到 0 座摸入 5万#1 单吊自摸！
        ushort[] wallHead =
        [
            PhysicalId(24, 0),
            PhysicalId(25, 0),
            PhysicalId(26, 0),
            PhysicalId(27, 0),
            PhysicalId(28, 0),
            PhysicalId(29, 0),
            PhysicalId(30, 0),
            PhysicalId(32, 0),
            PhysicalId(4, 1),
        ];
        return AssembleDeck(seat0, seat1, [], [], wallHead);
    }

    /// <summary>
    /// 逆推 Fisher-Yates 洗牌序列的确定性随机源：让 <see cref="GameState.Deal"/> 精确洗出指定的 136 张牌堆，
    /// 无需在发牌后手改权威状态，从而保证全部 7 端经真实同步流完全一致。
    /// </summary>
    private sealed class RiggedDeckRandomSource : IRandomSource
    {
        private readonly Queue<uint> _outputs = new();

        public RiggedDeckRandomSource(byte bankerSeat, ushort[][] desiredOrders)
        {
            _outputs.Enqueue(bankerSeat);

            foreach (ushort[] desiredOrder in desiredOrders)
            {
                Assert.Equal(136, desiredOrder.Length);
                ushort[] sim = new ushort[136];
                for (int i = 0; i < 136; i++)
                {
                    sim[i] = (ushort)(i + 1);
                }

                for (int index = 135; index >= 1; index--)
                {
                    ushort target = desiredOrder[index];
                    int swapIndex = -1;
                    for (int j = 0; j <= index; j++)
                    {
                        if (sim[j] == target)
                        {
                            swapIndex = j;
                            break;
                        }
                    }

                    Assert.True(swapIndex >= 0, $"牌堆缺少物理牌 id={target}。");
                    _outputs.Enqueue((uint)swapIndex);
                    (sim[index], sim[swapIndex]) = (sim[swapIndex], sim[index]);
                }
            }
        }

        public uint NextUInt() => _outputs.Count > 0 ? _outputs.Dequeue() : 0u;
    }
}
