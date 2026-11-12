using System.Net;

namespace Mahjong.Session.Network.Discovery;

/// <summary>
/// 发现报文的收发抽象：发一帧请求、收一帧应答，测试用内存实现替换。
/// 收集窗口、去重与限速由调用方施加，实现只负责单次收发。
/// </summary>
public interface IDiscoveryTransport : IDisposable
{
    /// <summary>发送一帧请求。</summary>
    /// <param name="payload">请求字节，通常是 9 字节。</param>
    /// <param name="target">目标端点，可以是定向广播地址。</param>
    /// <param name="broadcast">为 true 时按广播发送（套接字须已开启广播），为 false 时单播。</param>
    /// <param name="ct">取消令牌。</param>
    /// <returns>发送完成即结束的任务；取消时抛 <see cref="OperationCanceledException"/>。</returns>
    ValueTask SendAsync(ReadOnlyMemory<byte> payload, IPEndPoint target, bool broadcast, CancellationToken ct);

    /// <summary>接收一帧数据报。</summary>
    /// <param name="ct">取消令牌，收集窗口由调用方用它施加。</param>
    /// <returns>收到一帧时返回该数据报；收集窗口结束（内部接收超时）返回 <c>null</c>；取消时抛 <see cref="OperationCanceledException"/>。</returns>
    ValueTask<DiscoveryDatagram?> ReceiveAsync(CancellationToken ct);
}
