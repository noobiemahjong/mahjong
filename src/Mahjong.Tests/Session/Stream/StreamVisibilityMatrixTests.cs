using Mahjong.Session.Stream;
using Mahjong.Tests.Session.Support;
using Xunit;

namespace Mahjong.Tests.Session.Stream;

/// <summary>
/// 可见性矩阵逐格：13 个事件 × 4 个视角（本座 / 他座 / 观战 / 全景），每格断言完整 payload 字节与长度。
/// 「可见」定义为与全景流逐字节相同；手牌类降级为 2B 计数或 tileId = -1（长度不变）。
/// <see cref="StreamEventKind.RequestOpened"/> 是帧级可见性：不可见时整帧不产（无 0B 帧、不改 seq 语义）。
/// 事件主座位固定为 <see cref="StreamTestData.DefaultSeat"/>（2），故本座 = 2 号流、他座 = 0 号流。
/// 期望字节逐字节手写，不调用被测实现生成。
/// </summary>
public sealed class StreamVisibilityMatrixTests
{
    private static readonly VisibilityPolicy OwnerPolicy = VisibilityPolicy.ForSeat(StreamTestData.DefaultSeat);

    private static readonly VisibilityPolicy OtherPolicy = VisibilityPolicy.ForSeat(0);

    private static readonly VisibilityPolicy SpectatorPolicy = VisibilityPolicy.ForSpectator();

    private static readonly VisibilityPolicy PanoramaPolicy = VisibilityPolicy.ForPanorama();

    [Fact]
    public void RoundStarted_IsVisibleInAllFourViews()
    {
        byte[] full = [0x03, 0x02, 0x54, 0x00, 0x01];

        AssertCell(StreamEventKind.RoundStarted, OwnerPolicy, full);
        AssertCell(StreamEventKind.RoundStarted, OtherPolicy, full);
        AssertCell(StreamEventKind.RoundStarted, SpectatorPolicy, full);
        AssertCell(StreamEventKind.RoundStarted, PanoramaPolicy, full);
    }

    [Fact]
    public void TurnStarted_IsVisibleInAllFourViews()
    {
        byte[] full = [0x02, 0xBC, 0x02, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00];

        AssertCell(StreamEventKind.TurnStarted, OwnerPolicy, full);
        AssertCell(StreamEventKind.TurnStarted, OtherPolicy, full);
        AssertCell(StreamEventKind.TurnStarted, SpectatorPolicy, full);
        AssertCell(StreamEventKind.TurnStarted, PanoramaPolicy, full);
    }

    [Fact]
    public void Deal_OwnerAndPanoramaGetTileIds_OtherAndSpectatorGetCountOnly()
    {
        byte[] full = [0x02, 0x03, 0x01, 0x00, 0x02, 0x00, 0x03, 0x00];
        byte[] hidden = [0x02, 0x03];

        // C2：本座与全景 8B 真值；他座与观战 2B（seat + 真实张数）。
        AssertCell(StreamEventKind.Deal, OwnerPolicy, full);
        AssertCell(StreamEventKind.Deal, PanoramaPolicy, full);
        AssertCell(StreamEventKind.Deal, OtherPolicy, hidden);
        AssertCell(StreamEventKind.Deal, SpectatorPolicy, hidden);

        AssertGatedRowConsistency(StreamEventKind.Deal);
    }

    [Fact]
    public void HandSync_OwnerAndPanoramaGetTileIds_OtherAndSpectatorGetCountOnly()
    {
        byte[] full = [0x02, 0x03, 0x01, 0x00, 0x02, 0x00, 0x03, 0x00];
        byte[] hidden = [0x02, 0x03];

        // C2：HandSync 与 Deal 同布局、同降级规则。
        AssertCell(StreamEventKind.HandSync, OwnerPolicy, full);
        AssertCell(StreamEventKind.HandSync, PanoramaPolicy, full);
        AssertCell(StreamEventKind.HandSync, OtherPolicy, hidden);
        AssertCell(StreamEventKind.HandSync, SpectatorPolicy, hidden);

        AssertGatedRowConsistency(StreamEventKind.HandSync);
    }

    [Fact]
    public void Drew_OwnerAndPanoramaGetRealId_OtherAndSpectatorGetMinusOne()
    {
        byte[] full = [0x02, 0x15, 0x00, 0x00, 0x00, 0x53, 0x00];
        byte[] hidden = [0x02, 0xFF, 0xFF, 0xFF, 0xFF, 0x53, 0x00];

        // C2：降级只把 tileId 置 -1，长度恒为 7B、wallCount 保留。
        AssertCell(StreamEventKind.Drew, OwnerPolicy, full);
        AssertCell(StreamEventKind.Drew, PanoramaPolicy, full);
        AssertCell(StreamEventKind.Drew, OtherPolicy, hidden);
        AssertCell(StreamEventKind.Drew, SpectatorPolicy, hidden);

        AssertGatedRowConsistency(StreamEventKind.Drew);
    }

    [Fact]
    public void Discarded_IsVisibleInAllFourViews()
    {
        byte[] full = [0x02, 0x04, 0x00, 0x15, 0x00];

        AssertCell(StreamEventKind.Discarded, OwnerPolicy, full);
        AssertCell(StreamEventKind.Discarded, OtherPolicy, full);
        AssertCell(StreamEventKind.Discarded, SpectatorPolicy, full);
        AssertCell(StreamEventKind.Discarded, PanoramaPolicy, full);
    }

    [Fact]
    public void Meld_IsVisibleInAllFourViews()
    {
        byte[] full = [0x02, 0x04, 0x04, 0x11, 0x00, 0x12, 0x00, 0x13, 0x00, 0x14, 0x00, 0xFF];

        AssertCell(StreamEventKind.Meld, OwnerPolicy, full);
        AssertCell(StreamEventKind.Meld, OtherPolicy, full);
        AssertCell(StreamEventKind.Meld, SpectatorPolicy, full);
        AssertCell(StreamEventKind.Meld, PanoramaPolicy, full);
    }

    [Fact]
    public void RequestOpened_OnlyTargetSeatAndPanoramaReceiveAFrame()
    {
        byte[] full =
        [
            0x07, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00,
            0x02,
            0x00,
            0x05, 0x00,
            0x67, 0x02, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00,
        ];

        // C11：本座 = true、他座 = false、观战 = false、全景 = true；投递时的载荷与全景逐字节相同。
        AssertDeliveredCell(StreamEventKind.RequestOpened, OwnerPolicy, full);
        AssertNoFrame(StreamEventKind.RequestOpened, OtherPolicy);
        AssertNoFrame(StreamEventKind.RequestOpened, SpectatorPolicy);
        AssertDeliveredCell(StreamEventKind.RequestOpened, PanoramaPolicy, full);

        Assert.True(OwnerPolicy.CanSeeRequestOpened(StreamTestData.DefaultSeat));
        Assert.False(OtherPolicy.CanSeeRequestOpened(StreamTestData.DefaultSeat));
        Assert.False(SpectatorPolicy.CanSeeRequestOpened(StreamTestData.DefaultSeat));
        Assert.True(PanoramaPolicy.CanSeeRequestOpened(StreamTestData.DefaultSeat));
    }

    [Fact]
    public void RequestClosed_IsBroadcastToAllFourViews()
    {
        byte[] full =
        [
            0x09, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00,
            0x00,
            0x05, 0x00,
            0x03, 0x02, 0x00, 0x15, 0x00,
        ];

        AssertCell(StreamEventKind.RequestClosed, OwnerPolicy, full);
        AssertCell(StreamEventKind.RequestClosed, OtherPolicy, full);
        AssertCell(StreamEventKind.RequestClosed, SpectatorPolicy, full);
        AssertCell(StreamEventKind.RequestClosed, PanoramaPolicy, full);
    }

    [Fact]
    public void RoundEnded_IsVisibleInAllFourViews()
    {
        byte[] full =
        [
            0x02,
            0x0A, 0x00, 0x00, 0x00,
            0xFB, 0xFF, 0xFF, 0xFF,
            0xFD, 0xFF, 0xFF, 0xFF,
            0xFE, 0xFF, 0xFF, 0xFF,
            0x03, 0x00,
        ];

        AssertCell(StreamEventKind.RoundEnded, OwnerPolicy, full);
        AssertCell(StreamEventKind.RoundEnded, OtherPolicy, full);
        AssertCell(StreamEventKind.RoundEnded, SpectatorPolicy, full);
        AssertCell(StreamEventKind.RoundEnded, PanoramaPolicy, full);
    }

    [Fact]
    public void GameEnded_IsVisibleInAllFourViews()
    {
        byte[] full =
        [
            0x64, 0x00, 0x00, 0x00,
            0xEC, 0xFF, 0xFF, 0xFF,
            0xE2, 0xFF, 0xFF, 0xFF,
            0xCE, 0xFF, 0xFF, 0xFF,
            0x00, 0x01, 0x02, 0x03,
            0x00,
        ];

        AssertCell(StreamEventKind.GameEnded, OwnerPolicy, full);
        AssertCell(StreamEventKind.GameEnded, OtherPolicy, full);
        AssertCell(StreamEventKind.GameEnded, SpectatorPolicy, full);
        AssertCell(StreamEventKind.GameEnded, PanoramaPolicy, full);
    }

    [Fact]
    public void SeatStateChanged_IsVisibleInAllFourViews()
    {
        byte[] full = [0x02, 0x02];

        AssertCell(StreamEventKind.SeatStateChanged, OwnerPolicy, full);
        AssertCell(StreamEventKind.SeatStateChanged, OtherPolicy, full);
        AssertCell(StreamEventKind.SeatStateChanged, SpectatorPolicy, full);
        AssertCell(StreamEventKind.SeatStateChanged, PanoramaPolicy, full);
    }

    [Fact]
    public void HorseRevealed_IsSamePayloadInAllFourViews()
    {
        byte[] full = [0x02, 0x15, 0x00];

        // C2：翻马是公开事件，四列「同载荷」，座位视角不置 -1。
        AssertCell(StreamEventKind.HorseRevealed, OwnerPolicy, full);
        AssertCell(StreamEventKind.HorseRevealed, OtherPolicy, full);
        AssertCell(StreamEventKind.HorseRevealed, SpectatorPolicy, full);
        AssertCell(StreamEventKind.HorseRevealed, PanoramaPolicy, full);
    }

    [Fact]
    public void CanSeeTileOf_MatchesTheMatrixForEveryRow()
    {
        StreamEventKind[] gated = [StreamEventKind.Deal, StreamEventKind.HandSync, StreamEventKind.Drew];
        Assert.Equal(13, StreamTestData.Kinds.Length);

        // C2：13 行 × 4 个座位流 —— 手牌类「是否与全景相同」必须逐格等于 CanSeeTileOf；
        // 其余行不看手牌可见性，任何座位都与全景逐字节相同。
        for (byte seat = 0; seat < 4; seat++)
        {
            VisibilityPolicy policy = VisibilityPolicy.ForSeat(seat);
            foreach (StreamEventKind kind in StreamTestData.Kinds)
            {
                if (kind == StreamEventKind.RequestOpened)
                {
                    // C11：请求帧按事件级可见性整帧取舍，判据是 CanSeeRequestOpened 而非载荷降级。
                    Assert.Equal(policy.CanSeeRequestOpened(StreamTestData.DefaultSeat), HasFrame(kind, policy));
                    continue;
                }

                bool identical = Encode(kind, policy).AsSpan().SequenceEqual(Encode(kind, PanoramaPolicy));
                if (gated.Contains(kind))
                {
                    Assert.Equal(policy.CanSeeTileOf(StreamTestData.DefaultSeat), identical);
                }
                else
                {
                    Assert.True(identical, $"{kind} 在座位 {seat} 流被意外过滤。");
                }
            }
        }

        // C2/C11：观战列 —— 三条手牌类恒降级、请求帧恒不产，其余行恒可见。
        foreach (StreamEventKind kind in StreamTestData.Kinds)
        {
            if (kind == StreamEventKind.RequestOpened)
            {
                Assert.False(SpectatorPolicy.CanSeeRequestOpened(StreamTestData.DefaultSeat));
                Assert.False(HasFrame(kind, SpectatorPolicy));
                continue;
            }

            bool identical = Encode(kind, SpectatorPolicy).AsSpan().SequenceEqual(Encode(kind, PanoramaPolicy));
            Assert.Equal(!gated.Contains(kind), identical);
        }
    }

    [Fact]
    public void CanSeeTileOf_AnswersPerSeatForAllFourSeats()
    {
        // C2：座位视角只看同座；观战恒 false；全景恒 true。
        for (byte seat = 0; seat < 4; seat++)
        {
            VisibilityPolicy policy = VisibilityPolicy.ForSeat(seat);
            Assert.Equal(StreamVisibility.Seat, policy.Kind);
            Assert.Equal(seat, policy.Seat);
            for (byte owner = 0; owner < 4; owner++)
            {
                Assert.Equal(owner == seat, policy.CanSeeTileOf(owner));
            }

            Assert.False(SpectatorPolicy.CanSeeTileOf(seat));
            Assert.True(PanoramaPolicy.CanSeeTileOf(seat));
        }

        Assert.Equal(StreamVisibility.Spectator, SpectatorPolicy.Kind);
        Assert.Equal(StreamVisibility.Panorama, PanoramaPolicy.Kind);
        Assert.Equal(byte.MaxValue, SpectatorPolicy.Seat);
        Assert.Equal(byte.MaxValue, PanoramaPolicy.Seat);
    }

    private static void AssertCell(StreamEventKind kind, VisibilityPolicy policy, byte[] expected)
    {
        byte[] actual = Encode(kind, policy);

        // 逐字节 + 长度：既判内容，也判「降级后长度不变 / 变 2B」。
        Assert.Equal(expected, actual);
        Assert.Equal(expected.Length, actual.Length);
    }

    /// <summary>按 <paramref name="policy"/> 把一条 <see cref="StreamTestData"/> 源事件走真实流路径，返回产出的帧。</summary>
    private static IReadOnlyList<StreamFrame> FramesOf(StreamEventKind kind, VisibilityPolicy policy)
    {
        var source = new FakeStreamSource();
        StreamSourceEvent sourceEvent = StreamTestData.Create(kind);
        sourceEvent.Tick = 1;
        source.Append(sourceEvent);
        return new SessionStream(source, policy).Drain(0);
    }

    /// <summary>该视角是否收到这一事件的帧（帧级可见性）。</summary>
    private static bool HasFrame(StreamEventKind kind, VisibilityPolicy policy) => FramesOf(kind, policy).Count == 1;

    /// <summary>可投递的帧：恰一帧且 payload 逐字节等于期望。</summary>
    private static void AssertDeliveredCell(StreamEventKind kind, VisibilityPolicy policy, byte[] expected)
    {
        StreamFrame frame = Assert.Single(FramesOf(kind, policy));
        Assert.Equal(kind, frame.Kind);
        Assert.Equal(expected, frame.Payload.ToArray());
        Assert.Equal(expected.Length, frame.Payload.Length);
    }

    /// <summary>帧级不可见：整帧不产（不是 0 字节帧）。</summary>
    private static void AssertNoFrame(StreamEventKind kind, VisibilityPolicy policy) =>
        Assert.Empty(FramesOf(kind, policy));

    /// <summary>三条手牌类行：每个视角「与全景相同」都必须等于该视角的 <c>CanSeeTileOf</c>。</summary>
    private static void AssertGatedRowConsistency(StreamEventKind kind)
    {
        byte[] panorama = Encode(kind, PanoramaPolicy);
        foreach (VisibilityPolicy policy in new[] { OwnerPolicy, OtherPolicy, SpectatorPolicy, PanoramaPolicy })
        {
            bool identical = Encode(kind, policy).AsSpan().SequenceEqual(panorama);
            Assert.Equal(policy.CanSeeTileOf(StreamTestData.DefaultSeat), identical);
        }
    }

    private static byte[] Encode(StreamEventKind kind, VisibilityPolicy policy) =>
        StreamPayloadEncoder.Encode(StreamTestData.Create(kind), policy);
}
