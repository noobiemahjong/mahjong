namespace Mahjong.Session.Stream;

/// <summary>
/// 可见性策略：一条流的视角与座位。它是可见性的唯一判据，分两层作用：
/// 手牌类 <see cref="StreamEventKind.Deal"/>、<see cref="StreamEventKind.HandSync"/>、<see cref="StreamEventKind.Drew"/>
/// 由编码侧按 <see cref="CanSeeTileOf"/> 降级 payload；<see cref="StreamEventKind.RequestOpened"/> 由流层按
/// <see cref="CanSeeRequestOpened"/> 决定是否产帧。编码侧与流层都不自行比较座位值。
/// 实例由 <see cref="SessionStreamFactory"/> 创建，不可变。
/// </summary>
public sealed class VisibilityPolicy
{
    /// <summary>没有座位的视角取值：不在 0–3 之内。</summary>
    private const byte NoSeat = byte.MaxValue;

    /// <summary>座位数。</summary>
    private const int SeatCount = 4;

    /// <summary>创建策略；构造面不公开，三个工厂按视角产生策略（流装配与客户端解码共用）。</summary>
    /// <param name="kind">观察视角。</param>
    /// <param name="seat">视角座位；没有座位的视角取 <see cref="NoSeat"/>。</param>
    private VisibilityPolicy(StreamVisibility kind, byte seat)
    {
        Kind = kind;
        Seat = seat;
    }

    /// <summary>观察视角。</summary>
    public StreamVisibility Kind { get; }

    /// <summary>视角座位：座位视角为 0–3；观战与全景没有座位，取值不在 0–3。</summary>
    public byte Seat { get; }

    /// <summary>创建座位视角策略。</summary>
    /// <param name="seat">座位 0–3。</param>
    /// <returns>新的座位视角策略。</returns>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="seat"/> 不在 0–3。</exception>
    public static VisibilityPolicy ForSeat(byte seat)
    {
        if (seat >= SeatCount)
        {
            throw new ArgumentOutOfRangeException(nameof(seat), seat, "座位必须在 0–3。");
        }

        return new VisibilityPolicy(StreamVisibility.Seat, seat);
    }

    /// <summary>创建观战视角策略。</summary>
    /// <returns>新的观战视角策略，身份盲。</returns>
    public static VisibilityPolicy ForSpectator() => new(StreamVisibility.Spectator, NoSeat);

    /// <summary>创建全景视角策略。</summary>
    /// <returns>新的全景视角策略，不过滤。</returns>
    public static VisibilityPolicy ForPanorama() => new(StreamVisibility.Panorama, NoSeat);

    /// <summary>本流能否看到 <paramref name="ownerSeat"/> 手牌的物理牌 id。</summary>
    /// <param name="ownerSeat">手牌所有者座位 0–3。</param>
    /// <returns>座位视角只在同一座位为 <c>true</c>；观战恒为 <c>false</c>；全景恒为 <c>true</c>。</returns>
    public bool CanSeeTileOf(byte ownerSeat) => Kind switch
    {
        StreamVisibility.Seat => Seat == ownerSeat,
        StreamVisibility.Panorama => true,
        _ => false,
    };

    /// <summary>本流能否收到 <paramref name="targetSeat"/> 打开的请求帧（<see cref="StreamEventKind.RequestOpened"/>）。</summary>
    /// <param name="targetSeat">请求的目标座位 0–3，取源事件里请求快照的座位。</param>
    /// <returns>座位视角只在同一座位为 <c>true</c>；观战恒为 <c>false</c>；全景恒为 <c>true</c>。</returns>
    internal bool CanSeeRequestOpened(byte targetSeat) => Kind switch
    {
        StreamVisibility.Seat => Seat == targetSeat,
        StreamVisibility.Panorama => true,
        _ => false,
    };
}
