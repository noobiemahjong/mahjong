namespace Mahjong.Session.Stream;

/// <summary>
/// 会话流工厂：装配四条座位流、一条观战流与一条全景流，共六个实例；同一座位恒返回同一实例。
/// 实例非线程安全，只在会话线程使用；六条流共享同一源序列与同一 seq。
/// </summary>
internal sealed class SessionStreamFactory : ISessionStreamFactory
{
    /// <summary>座位数。</summary>
    private const int SeatCount = 4;

    private readonly SessionStream[] _seats = new SessionStream[SeatCount];
    private readonly SessionStream _spectator;
    private readonly SessionStream _panorama;

    /// <summary>装配六条流；不编码、不读源序列。</summary>
    /// <param name="source">整场源事件序列的提供者。</param>
    /// <exception cref="ArgumentNullException"><paramref name="source"/> 为 null。</exception>
    internal SessionStreamFactory(IStreamEventSource source)
    {
        ArgumentNullException.ThrowIfNull(source);

        for (int seat = 0; seat < SeatCount; seat++)
        {
            _seats[seat] = new SessionStream(source, VisibilityPolicy.ForSeat((byte)seat));
        }

        _spectator = new SessionStream(source, VisibilityPolicy.ForSpectator());
        _panorama = new SessionStream(source, VisibilityPolicy.ForPanorama());
    }

    /// <inheritdoc />
    public ISessionStream ForSeat(byte seat)
    {
        if (seat >= SeatCount)
        {
            throw new ArgumentOutOfRangeException(nameof(seat), seat, "座位必须在 0–3。");
        }

        return _seats[seat];
    }

    /// <inheritdoc />
    public ISessionStream ForSpectator() => _spectator;

    /// <inheritdoc />
    public ISessionStream ForPanorama() => _panorama;
}
