using System.Net;

namespace Mahjong.Session.Network;

/// <summary>
/// 单帧读取结果。<see cref="FrameReadStatus.Frame"/> 时目标缓冲里恰好是一帧：前 4 字节为长度前缀
/// （小端 <c>u32</c>），有效字节数 = <c>4 + 该值</c>；其余状态不产生有效帧。
/// </summary>
public enum FrameReadStatus : byte
{
    /// <summary>读到完整一帧。</summary>
    Frame = 0,

    /// <summary>对端已关闭连接（读到 EOF），没有新帧。</summary>
    Closed = 1,

    /// <summary>帧边界被破坏：长度越界、缓冲不足或帧中途 EOF；调用方按坏帧断开。</summary>
    Malformed = 2,
}

/// <summary>
/// 一条已建立的连接：按帧读写，不解释 payload。实现只做 I/O 与帧边界，不读时钟、不碰会话，
/// 关闭由宿主统一归口，<see cref="Close"/> 只负责释放套接字。
/// </summary>
public interface IConnection : IAsyncDisposable
{
    /// <summary>对端端点；构造时取定，连接关闭后仍可读。</summary>
    EndPoint RemoteEndPoint { get; }

    /// <summary>连接是否仍可读写；<see cref="Close"/> 后为 false。</summary>
    bool IsOpen { get; }

    /// <summary>
    /// 读一整帧到 <paramref name="destination"/>：先读 4 字节长度前缀，再读 <c>length</c> 字节（type + payload），
    /// 因此目标缓冲至少要 <c>4 + FrameCodec.MaxFrameBytes</c>；交给 <c>FrameCodec.TryReadFrame</c> 的切片长度恒等于
    /// <c>4 + length</c>（U1 §3.5 的精确长度要求）。
    /// </summary>
    /// <param name="destination">接收缓冲；成功后前 <c>4 + length</c> 字节是一帧。</param>
    /// <param name="cancellationToken">取消令牌；连接被宿主要求关闭时取消。</param>
    /// <returns>读取结果；<see cref="FrameReadStatus.Malformed"/> 表示帧边界被破坏。</returns>
    /// <exception cref="ArgumentException"><paramref name="destination"/> 小于 5 字节，放不下长度前缀与 type。</exception>
    /// <exception cref="ObjectDisposedException">连接已关闭。</exception>
    ValueTask<FrameReadStatus> ReadFrameAsync(Memory<byte> destination, CancellationToken cancellationToken);

    /// <summary>发送一整帧（含长度前缀）；实现负责写满或抛异常，调用方不分片。</summary>
    /// <param name="frame">整帧字节，通常来自 codec 或编码器。</param>
    /// <param name="cancellationToken">取消令牌。</param>
    /// <exception cref="ObjectDisposedException">连接已关闭。</exception>
    ValueTask SendAsync(ReadOnlyMemory<byte> frame, CancellationToken cancellationToken);

    /// <summary>关闭连接并释放套接字；可重复调用，第二次起是 no-op。</summary>
    /// <param name="reason">关闭原因，只用于宿主日志，不上线。</param>
    void Close(string reason);
}
