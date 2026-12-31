using Mahjong.Core.Rules;
using Mahjong.Session;
using Mahjong.Session.Sync;
using Xunit;

namespace Mahjong.Tests.Session.Sync;

/// <summary>
/// 覆盖 M2.6 T-2 判据 C8：IPresentationSink 全部 14 个表现回调（含首轮跟庄、十二张落地横幅与补杠宣告）、NullPresentationSink，
/// 以及 DetachablePresentationSink 在 UiDetached 期间抑制回调、切回 UiAttached 后恢复。
/// </summary>
public sealed class PresentationSinkDetachTests
{
    [Fact]
    public void NullPresentationSink_HandlesAllCallbacksWithoutSideEffects()
    {
        IPresentationSink sink = NullPresentationSink.Instance;
        InvokeAllCallbacks(sink);
    }

    [Fact]
    public void DetachablePresentationSink_SuppressesAllCallbacksWhileDetached_AndResumesWhenAttached()
    {
        var recorder = new RecordingPresentationSink();
        var wrapper = new DetachablePresentationSink(recorder);

        // 1. 默认 Attached：全部 14 个回调正常转发
        Assert.False(wrapper.IsDetached);
        InvokeAllCallbacks(wrapper);
        Assert.Equal(14, recorder.Events.Count);
        recorder.Events.Clear();

        // 2. 通过 SeatControl(UiAttachMode.Detached) 进入追帧静默：14 个回调全部被抑制
        wrapper.ApplySeatControl(SeatControlPayload.ForUiAttachMode(0, UiAttachMode.Detached));
        Assert.True(wrapper.IsDetached);
        InvokeAllCallbacks(wrapper);
        wrapper.ApplySeatControl(SeatControlPayload.ForSeatState(1, SeatState.Grace));
        Assert.Empty(recorder.Events);

        // 3. 通过 SeatControl(UiAttachMode.Attached) 恢复表现：全部 14 个回调重新转发
        wrapper.ApplySeatControl(SeatControlPayload.ForUiAttachMode(0, UiAttachMode.Attached));
        Assert.False(wrapper.IsDetached);
        InvokeAllCallbacks(wrapper);
        Assert.Equal(14, recorder.Events.Count);
        Assert.Equal(
        [
            "RoundStarted",
            "Dealt",
            "TurnStarted",
            "Drew",
            "Discarded",
            "Meld",
            "HorseRevealed",
            "TilesRevealed",
            "RoundEnded",
            "GameEnded",
            "SeatStateChanged",
            "FirstRoundFollowDiscard",
            "TwelveCardsContractArmed",
            "SupplementKongDeclared",
        ],
        recorder.Events);
    }

    private static void InvokeAllCallbacks(IPresentationSink sink)
    {
        Tile sampleTile = new(1, new TileType(0, SuitType.Character, 1));
        Tile[] tiles = [sampleTile];
        var roundResult = new RoundResult(
            roundNo: 1,
            bankerSeat: 0,
            winnerSeat: 0,
            actionType: ScoreActionType.SelfDrawn,
            scoreDelta: [6, -2, -2, -2],
            totalScores: [6, -2, -2, -2]);

        sink.OnRoundStarted(1, 0, 84, 1);
        sink.OnDealt(0, tiles);
        sink.OnTurnStarted(0, 600);
        sink.OnDrew(0, sampleTile, 83);
        sink.OnDiscarded(0, 0, sampleTile);
        sink.OnMeld(1, MeldKind.Pong, tiles, 0);
        sink.OnHorseRevealed(0, sampleTile);
        sink.OnTilesRevealed(0, tiles);
        sink.OnRoundEnded(roundResult);
        sink.OnGameEnded([6, -2, -2, -2], [0, 1, 2, 3], "replay-1");
        sink.OnSeatStateChanged(1, SeatState.Bot);
        sink.OnFirstRoundFollowDiscard(0);
        sink.OnTwelveCardsContractArmed(1, 2);
        sink.OnSupplementKongDeclared(1, sampleTile);
    }

    private sealed class RecordingPresentationSink : IPresentationSink
    {
        public List<string> Events { get; } = [];

        public void OnRoundStarted(byte roundNo, byte bankerSeat, ushort wallCount, byte dealerStreak) => Events.Add("RoundStarted");

        public void OnDealt(byte seat, IReadOnlyList<Tile> tiles) => Events.Add("Dealt");

        public void OnTurnStarted(byte seat, long deadlineTick) => Events.Add("TurnStarted");

        public void OnDrew(byte seat, Tile tile, ushort wallCount) => Events.Add("Drew");

        public void OnDiscarded(byte seat, int slot, Tile tile) => Events.Add("Discarded");

        public void OnMeld(byte seat, MeldKind kind, IReadOnlyList<Tile> tiles, byte targetSeat) => Events.Add("Meld");

        public void OnHorseRevealed(byte horseSeat, Tile tile) => Events.Add("HorseRevealed");

        public void OnTilesRevealed(byte seat, IReadOnlyList<Tile> tiles) => Events.Add("TilesRevealed");

        public void OnRoundEnded(RoundResult result) => Events.Add("RoundEnded");

        public void OnGameEnded(IReadOnlyList<short> totalScores, IReadOnlyList<byte> ranking, string replayId) => Events.Add("GameEnded");

        public void OnSeatStateChanged(byte seat, SeatState state) => Events.Add("SeatStateChanged");

        public void OnFirstRoundFollowDiscard(byte bankerSeat) => Events.Add("FirstRoundFollowDiscard");

        public void OnTwelveCardsContractArmed(byte winnerSeat, byte payerSeat) => Events.Add("TwelveCardsContractArmed");

        public void OnSupplementKongDeclared(byte seat, Tile tile) => Events.Add("SupplementKongDeclared");
    }
}
