using Mahjong.Core.Flow;
using Mahjong.Core.Rules;
using Mahjong.Session;
using Mahjong.Session.Replay;
using Mahjong.Session.Sync;
using Mahjong.Tests.Session.Support;
using Xunit;

namespace Mahjong.Tests.Session.Replay;

/// <summary>
/// v2 写→读往返：覆盖全部 4 类同步原语（SyncValue/CardReveal/ActionAnswer/SeatControl）、
/// 跳过 <see cref="SeatControlKind.UiAttachMode"/>、保留托管 <see cref="SeatControlKind.SeatState"/>、
/// 同 tick 批共享帧号与空回放往返。
/// </summary>
public sealed class ReplayRoundTripTests
{
    [Fact]
    public void WriteThenRead_RoundTripsAllFourSyncKindsAndSkipsUiAttachMode()
    {
        using ReplayTempDirectory temp = new();
        ReplayHeader header = ReplayTestData.Header();
        (long Tick, SyncRecord Record)[] records = AllKindRecords();
        ReplayRound[] rounds = [new ReplayRound(1, 0, 2, [10, -5, -3, -2])];
        string path = temp.PathOf("round-trip.mjr");

        using (ReplayWriter writer = ReplayWriter.Create(path, header))
        {
            writer.MarkRoundStarted(1, 1);
            foreach ((long tick, SyncRecord record) in records)
            {
                writer.Append(tick, in record);
            }

            writer.MarkRoundEnded(ReplayTestData.MakeRoundResult(1, 2, 10, -5, -3, -2));
            writer.Close(rounds, ReplayTestData.FinalStateHash);
        }

        using ReplayReader reader = ReplayReader.Open(path);

        Assert.Equal(3, reader.FrameCount);
        IReadOnlyList<ReplayFrame> read = reader.ReadAll();
        Assert.Equal(records.Length, read.Count);
        for (int index = 0; index < records.Length; index++)
        {
            Assert.Equal(records[index].Tick, read[index].AuthorityTick);
            Assert.Equal(records[index].Record, read[index].Record);
        }

        Assert.Equal(new[] { 0, 0, 1, 1, 1, 2 }, read.Select(frame => frame.FrameIndex));
        ReplayRound round = Assert.Single(reader.Rounds);
        Assert.Equal(rounds[0].RoundNo, round.RoundNo);
        Assert.Equal(rounds[0].StartTick, round.StartTick);
        Assert.Equal(rounds[0].WinnerSeat, round.WinnerSeat);
        Assert.Equal(rounds[0].ScoreDelta, round.ScoreDelta);
        Assert.True(reader.IsCompleted);
        Assert.Equal(Convert.FromHexString(ReplayTestData.FinalStateHash), reader.FinalStateHash.ToArray());

        // 录制面：注入 UiDetached/UiAttached 控制帧，经 ReplayRecorder 后被跳过且不影响连续 Seq 与托管 SeatState。
        string recordedPath = temp.PathOf("recorded.mjr");
        using (ReplayRecorder recorder = new(ReplayWriter.Create(recordedPath, header)))
        {
            recorder.OnRoundStarted(1, 1);
            recorder.Write(1, SyncRecord.FromSeatControl(SeatControlPayload.ForUiAttachMode(0, UiAttachMode.Detached), 0));
            foreach ((long tick, SyncRecord record) in records)
            {
                recorder.Write(tick, in record);
            }

            recorder.Write(3, SyncRecord.FromSeatControl(SeatControlPayload.ForUiAttachMode(0, UiAttachMode.Attached), 0));
            recorder.OnRoundEnded(ReplayTestData.MakeRoundResult(1, 2, 10, -5, -3, -2));
            recorder.Complete(ReplayTestData.FinalStateHash);
        }

        using ReplayReader recorded = ReplayReader.Open(recordedPath);
        IReadOnlyList<ReplayFrame> recordedFrames = recorded.ReadAll();
        Assert.Equal(records.Length, recordedFrames.Count);
        Assert.DoesNotContain(
            recordedFrames,
            frame => frame.Record.Kind == SyncKind.SeatControl
                && frame.Record.SeatControl.ControlKind == SeatControlKind.UiAttachMode);
        Assert.Contains(
            recordedFrames,
            frame => frame.Record.Kind == SyncKind.SeatControl
                && frame.Record.SeatControl.ControlKind == SeatControlKind.SeatState);
    }

    [Fact]
    public void EmptyReplay_RoundTripsAsZeroFrames()
    {
        using ReplayTempDirectory temp = new();
        string path = temp.PathOf("empty.mjr");

        using (ReplayWriter writer = ReplayWriter.Create(path, ReplayTestData.Header()))
        {
            writer.Close(ReplayTestData.FinalStateHash);
        }

        using ReplayReader reader = ReplayReader.Open(path);

        Assert.Equal(0, reader.FrameCount);
        Assert.Empty(reader.ReadAll());
        Assert.Empty(reader.Rounds);
        Assert.True(reader.IsCompleted);
        Assert.Equal(Convert.FromHexString(ReplayTestData.FinalStateHash), reader.FinalStateHash.ToArray());
    }

    [Fact]
    public void GetFramesFrom_SlicesByTopLevelFrameIndex()
    {
        using ReplayTempDirectory temp = new();
        string path = temp.PathOf("slice.mjr");
        (long Tick, SyncRecord Record)[] records = AllKindRecords();

        using (ReplayWriter writer = ReplayWriter.Create(path, ReplayTestData.Header()))
        {
            foreach ((long tick, SyncRecord record) in records)
            {
                writer.Append(tick, in record);
            }

            writer.Close(ReplayTestData.FinalStateHash);
        }

        using ReplayReader reader = ReplayReader.Open(path);

        Assert.Equal(records.Length, reader.GetFramesFrom(0).Count);
        IReadOnlyList<ReplayFrame> fromSecond = reader.GetFramesFrom(2);
        ReplayFrame single = Assert.Single(fromSecond);
        Assert.Equal(2, single.FrameIndex);
        Assert.Equal(SyncKind.SeatControl, single.Record.Kind);
        Assert.Equal(4, reader.GetFramesFrom(1).Count);
        Assert.Empty(reader.GetFramesFrom(3));
        Assert.Throws<ArgumentOutOfRangeException>(() => reader.GetFramesFrom(-1));
    }

    [Fact]
    public void ReadingTwice_YieldsIdenticalFrames()
    {
        using ReplayTempDirectory temp = new();
        string path = temp.Write("twice.mjr", ReplayTestData.ValidReplayBytes());

        using ReplayReader reader = ReplayReader.Open(path);
        IReadOnlyList<ReplayFrame> first = reader.ReadAll();
        IReadOnlyList<ReplayFrame> second = reader.ReadAll();

        Assert.Equal(first, second);
    }

    private static (long Tick, SyncRecord Record)[] AllKindRecords() =>
    [
        (1, ReplayTestData.SyncBanker(1, 0, 1)),
        (1, ReplayTestData.SyncReveal(2, ZoneKind.Hand, 0, 0, 1, RevealReason.Deal)),
        (2, ReplayTestData.SyncReveal(3, ZoneKind.Hand, 0, 13, 21, RevealReason.Draw)),
        (2, ReplayTestData.SyncAnswer(4, 1, 0, CommandVerb.Discard, 0, 2)),
        (2, ReplayTestData.SyncReveal(5, ZoneKind.Revealed, ZoneId.PublicSeat, 0, 33, RevealReason.Horse)),
        (3, ReplayTestData.SyncSeatState(6, 2, SeatState.Bot)),
    ];
}
