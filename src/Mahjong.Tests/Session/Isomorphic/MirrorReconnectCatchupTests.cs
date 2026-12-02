using Mahjong.Core.Flow;
using Mahjong.Core.Rules;
using Mahjong.Session;
using Mahjong.Session.Sync;
using Mahjong.Tests.Content.Tables;
using Mahjong.Tests.Session.Support;
using Xunit;

namespace Mahjong.Tests.Session.Isomorphic;

/// <summary>
/// M2.6 T-3b 判据 C7 中途断线重连与局中观战追帧对拍测试：
/// 在第 3、5、7 局随机决策点销毁并重建座位镜像与身份盲观战镜像，挂 <c>UiDetached = true</c>
/// 从 <c>seq = 1</c> 追帧到当前 <c>LastSeq</c> 再切回 <c>UiAttached</c>，断言状态、公开哈希、
/// 决策轨迹与未决 <c>DecisionId</c> 与持续在线镜像完全一致，且追帧期 <see cref="IPresentationSink"/> 零误触。
/// </summary>
[Collection("table-catalog")]
public sealed class MirrorReconnectCatchupTests
{
    private readonly TableCatalogFixture _fixture;

    public MirrorReconnectCatchupTests(TableCatalogFixture fixture) => _fixture = fixture;

    [Fact]
    public void C7_MidGameReconnectAndSpectatorJoin_InRounds3_5_7_MatchesOnlineMirrorsWithZeroCatchupCallbacks()
    {
        var harness = new SevenWayParityHarness(SessionTestSupport.Content, _fixture.Catalog, seed: 303);
        harness.StartAll();

        byte[] targetRounds = [3, 5, 7];
        int[] targetDecisionOffsets = [7, 13, 9];
        byte[] reconnectSeats = [0, 2, 3];
        bool[] verified = new bool[targetRounds.Length];
        int[] roundDecisionCounter = new int[targetRounds.Length];

        int steps = 0;
        while (!harness.Authority.IsGameOver)
        {
            Assert.True(++steps <= 100_000);
            int traceBefore = harness.AuthorityTrace.Entries.Count;
            harness.StepAndVerify();

            byte currentRound = harness.Authority.State.RoundNo;
            for (int idx = 0; idx < targetRounds.Length; idx++)
            {
                if (verified[idx] || currentRound != targetRounds[idx])
                {
                    continue;
                }

                if (harness.AuthorityTrace.Entries.Count > traceBefore)
                {
                    roundDecisionCounter[idx]++;
                }

                // 在目标局的第 N 个决策点（且权威端处于未决决策点）执行中途重连与观战追帧校验
                if (roundDecisionCounter[idx] >= targetDecisionOffsets[idx]
                    && harness.Authority.ActiveDecision is not null)
                {
                    verified[idx] = true;
                    byte seat = reconnectSeats[idx];

                    // 1. 座位镜像中途销毁并从 seq=1 追帧（使用 SeatControl UiDetached / UiAttached）
                    var reconnectedSeat = harness.CreateAndCatchUpMirror(
                        SyncStreamViewer.ForSeat(seat),
                        useSeatControlUiAttach: true);

                    Assert.Equal(harness.SeatMirrors[seat].CurrentDecisionId, reconnectedSeat.Mirror.CurrentDecisionId);
                    Assert.Equal(harness.SeatMirrors[seat].ActiveDecision?.DecisionId, reconnectedSeat.Mirror.ActiveDecision?.DecisionId);
                    Assert.Equal(
                        StateHash.ComputePublicView(harness.SeatMirrors[seat].State, seat),
                        StateHash.ComputePublicView(reconnectedSeat.Mirror.State, seat));
                    SevenWayParityHarness.AssertTraceEqual(harness.SeatTraces[seat].Entries, reconnectedSeat.Trace.Entries);
                    Assert.Equal(harness.Hub.ForSeat(seat).LastSeq, reconnectedSeat.Channel.LastAppliedSeq);
                    Assert.Equal(0, reconnectedSeat.InnerSink.TotalCallbacks);

                    // 2. 身份盲观战镜像中途加入并从 seq=1 追帧
                    var joinedSpectator = harness.CreateAndCatchUpMirror(
                        SyncStreamViewer.Spectator,
                        useSeatControlUiAttach: true);

                    Assert.Equal(harness.SpectatorMirror.CurrentDecisionId, joinedSpectator.Mirror.CurrentDecisionId);
                    Assert.Equal(harness.SpectatorMirror.ActiveDecision?.DecisionId, joinedSpectator.Mirror.ActiveDecision?.DecisionId);
                    SevenWayParityHarness.AssertSpectatorPublicStateEqual(harness.SpectatorMirror.State, joinedSpectator.Mirror.State);
                    SevenWayParityHarness.AssertTraceEqual(harness.SpectatorTrace.Entries, joinedSpectator.Trace.Entries);
                    Assert.Equal(harness.Hub.ForSpectator().LastSeq, joinedSpectator.Channel.LastAppliedSeq);
                    Assert.Equal(0, joinedSpectator.InnerSink.TotalCallbacks);

                    // 3. 切回 UiAttached 后继续跟随权威推进若干 tick，确认表现回调正常恢复且持续同步
                    long seatTick = reconnectedSeat.Mirror.Tick;
                    long specTick = joinedSpectator.Mirror.Tick;
                    for (int follow = 0; follow < 15 && !harness.Authority.IsGameOver; follow++)
                    {
                        harness.StepAndVerify();

                        reconnectedSeat.Channel.PullFrom(harness.Hub.ForSeat(seat));
                        while (reconnectedSeat.Channel.PendingCount > 0 || reconnectedSeat.Channel.PendingSeatControlCount > 0)
                        {
                            reconnectedSeat.Mirror.Step(++seatTick);
                        }

                        joinedSpectator.Channel.PullFrom(harness.Hub.ForSpectator());
                        while (joinedSpectator.Channel.PendingCount > 0 || joinedSpectator.Channel.PendingSeatControlCount > 0)
                        {
                            joinedSpectator.Mirror.Step(++specTick);
                        }
                    }

                    Assert.True(reconnectedSeat.InnerSink.TotalCallbacks > 0, "UiAttached 后重连座位镜像必须恢复触发表现回调。");
                    Assert.True(joinedSpectator.InnerSink.TotalCallbacks > 0, "UiAttached 后中途观战镜像必须恢复触发表现回调。");
                    Assert.Equal(
                        StateHash.ComputePublicView(harness.Authority.State, seat),
                        StateHash.ComputePublicView(reconnectedSeat.Mirror.State, seat));
                    SevenWayParityHarness.AssertSpectatorPublicStateEqual(harness.Authority.State, joinedSpectator.Mirror.State);
                }
            }
        }

        Assert.All(verified, v => Assert.True(v, "必须在第 3、5、7 局全部完成重连与观战追帧验证。"));
        harness.AssertFinalPanoramaParity();
    }
}
