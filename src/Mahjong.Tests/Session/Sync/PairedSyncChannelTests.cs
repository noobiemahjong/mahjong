using Mahjong.Core.Flow;
using Mahjong.Core.Rules;
using Mahjong.Session;
using Mahjong.Session.Sync;
using Xunit;

namespace Mahjong.Tests.Session.Sync;

/// <summary>
/// 覆盖 M2.6 T-2 判据 C3、C4 与 C5：成对 ISyncChannel 权威/镜像同构消费、不可见槽位返回 Tile.Unknown、
/// 未到达返回 false、错序/断号立即抛 SyncStreamMismatchException，以及表现层倒计时估时器。
/// </summary>
public sealed class PairedSyncChannelTests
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

    [Fact]
    public void PairedApi_SameFlowBodyWorksAcrossAuthorityAndAllSixMirrors()
    {
        var hub = new SyncStreamHub();
        var authority = new AuthoritySyncChannel(hub, initialAuthorityTick: 10);

        Tile seat0Tile = MakeTile(1);   // 1 万 #1
        Tile seat1Tile = MakeTile(37);  // 1 筒 #1
        var answer = new ActionAnswerPayload(DecisionId: 7, Seat: 0, CommandVerb.Discard, Slot: 0, AuthorityTick: 14);

        // 权威端执行同构流程片段
        (long banker, Tile r0, Tile r1, Tile publicDiscard, ActionAnswerPayload resolvedAnswer) authResult =
            RunIsomorphicStep(authority, seat0Tile, seat1Tile, answer);

        Assert.Equal(2, authResult.banker);
        Assert.Equal(seat0Tile, authResult.r0);
        Assert.Equal(seat1Tile, authResult.r1);
        Assert.Equal(seat0Tile, authResult.publicDiscard);
        Assert.Equal(answer, authResult.resolvedAnswer);
        Assert.Equal(14, authority.CurrentAuthorityTick);

        // 全部 6 个镜像视角用同一段无分支业务体消费各自视角流
        SyncStreamViewer[] viewers =
        [
            SyncStreamViewer.ForSeat(0),
            SyncStreamViewer.ForSeat(1),
            SyncStreamViewer.ForSeat(2),
            SyncStreamViewer.ForSeat(3),
            SyncStreamViewer.Spectator,
            SyncStreamViewer.Panorama,
        ];

        foreach (SyncStreamViewer viewer in viewers)
        {
            var mirror = new MirrorSyncChannel(viewer);
            ISyncStream stream = viewer.Kind switch
            {
                SyncStreamViewerKind.Seat => hub.ForSeat(viewer.Seat),
                SyncStreamViewerKind.Spectator => hub.ForSpectator(),
                _ => hub.ForPanorama(),
            };

            Assert.Equal(stream.LastSeq, mirror.PullFrom(stream));
            var mirrorResult = RunIsomorphicStep(mirror, Tile.Unknown, Tile.Unknown, authorityAnswer: null);

            Assert.Equal(2, mirrorResult.banker);
            Assert.Equal(seat0Tile, mirrorResult.publicDiscard);
            Assert.Equal(answer, mirrorResult.resolvedAnswer);
            Assert.Equal(14, mirror.CurrentAuthorityTick);
            Assert.Equal(0, mirror.PendingCount);
            Assert.Equal(stream.LastSeq, mirror.LastAppliedSeq);

            // 私有揭示可见性验证：不可见直接返回 Tile.Unknown，可见返回真牌
            bool canSee0 = viewer.Kind == SyncStreamViewerKind.Panorama
                || (viewer.Kind == SyncStreamViewerKind.Seat && viewer.Seat == 0);
            bool canSee1 = viewer.Kind == SyncStreamViewerKind.Panorama
                || (viewer.Kind == SyncStreamViewerKind.Seat && viewer.Seat == 1);

            Assert.Equal(canSee0 ? seat0Tile : Tile.Unknown, mirrorResult.r0);
            Assert.Equal(canSee1 ? seat1Tile : Tile.Unknown, mirrorResult.r1);
        }
    }

    [Fact]
    public void Mirror_ReturnsFalseWhenVisibleRecordNotArrived_AndTrueUnknownForInvisibleReveal()
    {
        var mirrorSeat0 = new MirrorSyncChannel(SyncStreamViewer.ForSeat(0));

        // 队空时可见同步原语一律返回 false（非阻塞 WaitUntil）
        Assert.False(mirrorSeat0.TrySyncValue(SyncTag.Banker, 0, out _));
        Assert.False(mirrorSeat0.TrySyncReveal(ZoneKind.Hand, 0, 0, Tile.Unknown, RevealReason.Deal, privateViewerSeat: 0, out _));
        Assert.False(mirrorSeat0.TrySyncReveal(ZoneKind.Discard, 1, 0, Tile.Unknown, RevealReason.Discard, privateViewerSeat: null, out _));
        Assert.False(mirrorSeat0.TrySyncAnswer(1, null, out _));

        // 队空时不可见的他人私有揭示立即返回 true + Tile.Unknown
        Assert.True(mirrorSeat0.TrySyncReveal(ZoneKind.Hand, 1, 0, Tile.Unknown, RevealReason.Deal, privateViewerSeat: 1, out Tile unknown));
        Assert.True(unknown.IsUnknown);
        Assert.Equal(TileType.Unknown, unknown.Type);
    }

    [Fact]
    public void Mirror_ThrowsSyncStreamMismatchException_OnAnyHeadOrSeqMismatch()
    {
        // 1. 种类错位：队头是 ActionAnswer，期望 SyncValue
        var m1 = new MirrorSyncChannel(SyncStreamViewer.ForSeat(0));
        m1.Enqueue(SyncRecord.FromActionAnswer(new ActionAnswerPayload(1, 0, CommandVerb.Pass, 0, 5), seq: 1));
        Assert.Throws<SyncStreamMismatchException>(() => m1.TrySyncValue(SyncTag.Banker, 0, out _));
        Assert.Equal(1, m1.PendingCount); // 抛异常后不静默跳过队头

        // 2. CardReveal 字段错位（Zone / Seat / Slot）
        var m2 = new MirrorSyncChannel(SyncStreamViewer.ForSeat(0));
        m2.Enqueue(SyncRecord.FromCardReveal(new CardRevealPayload(ZoneKind.Hand, 0, 2, 10, RevealReason.Draw), seq: 1));
        Assert.Throws<SyncStreamMismatchException>(() =>
            m2.TrySyncReveal(ZoneKind.Hand, 0, 1, Tile.Unknown, RevealReason.Draw, privateViewerSeat: 0, out _));
        Assert.Throws<SyncStreamMismatchException>(() =>
            m2.TrySyncReveal(ZoneKind.Discard, 0, 2, Tile.Unknown, RevealReason.Discard, privateViewerSeat: null, out _));
        Assert.Equal(1, m2.PendingCount);

        // 3. ActionAnswer DecisionId 错位
        var m3 = new MirrorSyncChannel(SyncStreamViewer.Spectator);
        m3.Enqueue(SyncRecord.FromActionAnswer(new ActionAnswerPayload(DecisionId: 9, Seat: 2, CommandVerb.Pong, 0, 12), seq: 1));
        Assert.Throws<SyncStreamMismatchException>(() => m3.TrySyncAnswer(decisionId: 8, null, out _));
        Assert.Equal(1, m3.PendingCount);

        // 4. Seq 断号或乱序
        var m4 = new MirrorSyncChannel(SyncStreamViewer.ForSeat(1));
        m4.Enqueue(SyncRecord.FromSyncValue(new SyncValuePayload(SyncTag.Banker, 1, 1), seq: 1));
        Assert.Throws<SyncStreamMismatchException>(() =>
            m4.Enqueue(SyncRecord.FromActionAnswer(new ActionAnswerPayload(1, 1, CommandVerb.Pass, 0, 2), seq: 3)));

        // 5. 非法 TileId（0 或 137）
        var m5 = new MirrorSyncChannel(SyncStreamViewer.ForSeat(0));
        m5.Enqueue(SyncRecord.FromCardReveal(new CardRevealPayload(ZoneKind.Hand, 0, 0, 0, RevealReason.Deal), seq: 1));
        Assert.Throws<SyncStreamMismatchException>(() =>
            m5.TrySyncReveal(ZoneKind.Hand, 0, 0, Tile.Unknown, RevealReason.Deal, privateViewerSeat: 0, out _));
    }

    [Fact]
    public void Mirror_RoutesSeatControlOutOfBandWithoutDisruptingMainSyncRecords()
    {
        var hub = new SyncStreamHub();
        var authority = new AuthoritySyncChannel(hub, initialAuthorityTick: 1);
        authority.TrySyncValue(SyncTag.Banker, 3, out _);
        authority.PublishSeatState(seat: 2, SeatState.Bot);
        authority.TrySyncAnswer(1, new ActionAnswerPayload(1, 3, CommandVerb.Pass, 0, 2), out _);

        var mirror = new MirrorSyncChannel(SyncStreamViewer.Spectator);
        mirror.PullFrom(hub.ForSpectator());

        // SeatControl 被分流到控制队列，不阻断主流程消费
        Assert.True(mirror.TryDequeueSeatControl(out SeatControlPayload control));
        Assert.Equal(SeatControlKind.SeatState, control.ControlKind);
        Assert.Equal((byte)2, control.Seat);
        Assert.Equal((byte)SeatState.Bot, control.Value);
        Assert.False(mirror.TryDequeueSeatControl(out _));

        Assert.True(mirror.TrySyncValue(SyncTag.Banker, 0, out long banker));
        Assert.Equal(3, banker);
        Assert.True(mirror.TrySyncAnswer(1, null, out ActionAnswerPayload answer));
        Assert.Equal(CommandVerb.Pass, answer.Verb);
    }

    [Fact]
    public void PresentationCountdownEstimator_UsesBatchAuthorityTickAndExternalMonoClock()
    {
        var estimator = new PresentationCountdownEstimator(tickRate: 10);
        Assert.False(estimator.HasAnchor);
        Assert.Equal(0.0, estimator.EstimateTick(nowMonoSeconds: 5.0));

        // 锚点：authorityTick=100 @ mono=20.0s；在 mono=21.5s 时预计 tick = 100 + 1.5 * 10 = 115
        estimator.OnBatchReceived(authorityTick: 100, monoSeconds: 20.0);
        Assert.True(estimator.HasAnchor);
        Assert.Equal(115.0, estimator.EstimateTick(nowMonoSeconds: 21.5), precision: 6);
        Assert.Equal(3.5, estimator.EstimateRemainingSeconds(deadlineTick: 150, nowMonoSeconds: 21.5), precision: 6);

        // 单调回抖不倒退；超过 deadline 剩余秒数钳制为 0
        Assert.Equal(100.0, estimator.EstimateTick(nowMonoSeconds: 19.0), precision: 6);
        Assert.Equal(0.0, estimator.EstimateRemainingSeconds(deadlineTick: 150, nowMonoSeconds: 30.0), precision: 6);

        // 新批次刷新锚点
        estimator.OnBatchReceived(authorityTick: 120, monoSeconds: 22.0);
        Assert.Equal(125.0, estimator.EstimateTick(nowMonoSeconds: 22.5), precision: 6);
    }

    [Fact]
    public void TrySyncRevealWithSlot_RoundTripsPublicRevealSlotAndTileAcrossAllSixMirrors()
    {
        var hub = new SyncStreamHub();
        var authority = new AuthoritySyncChannel(hub, initialAuthorityTick: 10);
        Tile meldA = MakeTile(5); // 2 万 #1
        Tile meldB = MakeTile(6); // 2 万 #2

        Assert.True(authority.TrySyncRevealWithSlot(ZoneKind.Hand, seat: 1, authoritySlot: 3, meldA, RevealReason.MeldMaterial, out int authSlotA, out Tile authTileA));
        Assert.True(authority.TrySyncRevealWithSlot(ZoneKind.Hand, seat: 1, authoritySlot: 9, meldB, RevealReason.MeldMaterial, out int authSlotB, out Tile authTileB));
        Assert.Equal(3, authSlotA);
        Assert.Equal(meldA, authTileA);
        Assert.Equal(9, authSlotB);
        Assert.Equal(meldB, authTileB);

        SyncStreamViewer[] viewers =
        [
            SyncStreamViewer.ForSeat(0),
            SyncStreamViewer.ForSeat(1),
            SyncStreamViewer.ForSeat(2),
            SyncStreamViewer.ForSeat(3),
            SyncStreamViewer.Spectator,
            SyncStreamViewer.Panorama,
        ];

        foreach (SyncStreamViewer viewer in viewers)
        {
            var mirror = new MirrorSyncChannel(viewer);
            Assert.False(mirror.TrySyncRevealWithSlot(ZoneKind.Hand, seat: 1, authoritySlot: 0, Tile.Unknown, RevealReason.MeldMaterial, out int emptySlot, out Tile emptyTile));
            Assert.Equal(-1, emptySlot);
            Assert.True(emptyTile.IsUnknown);

            ISyncStream stream = viewer.Kind switch
            {
                SyncStreamViewerKind.Seat => hub.ForSeat(viewer.Seat),
                SyncStreamViewerKind.Spectator => hub.ForSpectator(),
                _ => hub.ForPanorama(),
            };

            Assert.Equal(2, mirror.PullFrom(stream));
            Assert.True(mirror.TrySyncRevealWithSlot(ZoneKind.Hand, seat: 1, authoritySlot: 0, Tile.Unknown, RevealReason.MeldMaterial, out int slotA, out Tile tileA));
            Assert.True(mirror.TrySyncRevealWithSlot(ZoneKind.Hand, seat: 1, authoritySlot: 0, Tile.Unknown, RevealReason.MeldMaterial, out int slotB, out Tile tileB));
            Assert.Equal(3, slotA);
            Assert.Equal(meldA, tileA);
            Assert.Equal(9, slotB);
            Assert.Equal(meldB, tileB);
            Assert.Equal(0, mirror.PendingCount);
            Assert.Equal(2, mirror.LastAppliedSeq);
        }
    }

    [Fact]
    public void TrySyncRevealWithSlot_ThrowsSyncStreamMismatchException_OnKindOrFieldMismatch()
    {
        // 1. 种类错位：队头是 ActionAnswer，期望 CardReveal
        var m1 = new MirrorSyncChannel(SyncStreamViewer.Spectator);
        m1.Enqueue(SyncRecord.FromActionAnswer(new ActionAnswerPayload(1, 0, CommandVerb.Pass, 0, 5), seq: 1));
        Assert.Throws<SyncStreamMismatchException>(() =>
            m1.TrySyncRevealWithSlot(ZoneKind.Hand, seat: 0, authoritySlot: 0, Tile.Unknown, RevealReason.MeldMaterial, out _, out _));
        Assert.Equal(1, m1.PendingCount);

        // 2. 字段错位（Zone / Seat / Reason）
        var m2 = new MirrorSyncChannel(SyncStreamViewer.ForSeat(2));
        m2.Enqueue(SyncRecord.FromCardReveal(new CardRevealPayload(ZoneKind.Hand, 1, 4, 10, RevealReason.MeldMaterial), seq: 1));
        Assert.Throws<SyncStreamMismatchException>(() =>
            m2.TrySyncRevealWithSlot(ZoneKind.Discard, seat: 1, authoritySlot: 0, Tile.Unknown, RevealReason.MeldMaterial, out _, out _));
        Assert.Throws<SyncStreamMismatchException>(() =>
            m2.TrySyncRevealWithSlot(ZoneKind.Hand, seat: 0, authoritySlot: 0, Tile.Unknown, RevealReason.MeldMaterial, out _, out _));
        Assert.Throws<SyncStreamMismatchException>(() =>
            m2.TrySyncRevealWithSlot(ZoneKind.Hand, seat: 1, authoritySlot: 0, Tile.Unknown, RevealReason.Discard, out _, out _));
        Assert.Equal(1, m2.PendingCount);

        // 3. 非法 TileId
        var m3 = new MirrorSyncChannel(SyncStreamViewer.Panorama);
        m3.Enqueue(SyncRecord.FromCardReveal(new CardRevealPayload(ZoneKind.Hand, 1, 4, 137, RevealReason.MeldMaterial), seq: 1));
        Assert.Throws<SyncStreamMismatchException>(() =>
            m3.TrySyncRevealWithSlot(ZoneKind.Hand, seat: 1, authoritySlot: 0, Tile.Unknown, RevealReason.MeldMaterial, out _, out _));
        Assert.Equal(1, m3.PendingCount);
    }

    private static (long banker, Tile r0, Tile r1, Tile publicDiscard, ActionAnswerPayload resolvedAnswer)
        RunIsomorphicStep(ISyncChannel channel, Tile seat0Tile, Tile seat1Tile, ActionAnswerPayload? authorityAnswer)
    {
        Assert.True(channel.TrySyncValue(SyncTag.Banker, 2, out long banker));
        Assert.True(channel.TrySyncReveal(ZoneKind.Hand, 0, 0, seat0Tile, RevealReason.Deal, privateViewerSeat: 0, out Tile r0));
        Assert.True(channel.TrySyncReveal(ZoneKind.Hand, 1, 0, seat1Tile, RevealReason.Deal, privateViewerSeat: 1, out Tile r1));
        Assert.True(channel.TrySyncReveal(ZoneKind.Discard, 0, 0, seat0Tile, RevealReason.Discard, privateViewerSeat: null, out Tile publicDiscard));
        Assert.True(channel.TrySyncAnswer(7, authorityAnswer, out ActionAnswerPayload resolvedAnswer));
        return (banker, r0, r1, publicDiscard, resolvedAnswer);
    }
}
