namespace Mahjong.Session.Stream;

/// <summary>
/// 会话流工厂：随会话装配四条座位流、一条观战流与一条全景流，共六个实例；同一座位恒返回同一实例。
/// 实例非线程安全，只在会话线程使用。
/// </summary>
public interface ISessionStreamFactory
{
    /// <summary>取座位视角的流。</summary>
    /// <param name="seat">座位 0–3。</param>
    /// <returns>该座位对应的流；同一座位重复调用返回同一实例。</returns>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="seat"/> 不在 0–3。</exception>
    ISessionStream ForSeat(byte seat);

    /// <summary>取观战视角的流。</summary>
    /// <returns>单实例，身份盲，不返回 null。</returns>
    ISessionStream ForSpectator();

    /// <summary>取全景视角的流。</summary>
    /// <returns>单实例，不过滤；录制只接这一条流，不返回 null。</returns>
    ISessionStream ForPanorama();
}
