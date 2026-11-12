using System.Net;
using System.Net.Sockets;

namespace Mahjong.Session.Network.Discovery;

/// <summary>
/// 发现报文的 UDP 实现：一个 IPv4 套接字同时承担广播发送、单播发送与应答接收，本地端口由系统分配。
/// 套接字在构造时开启 <c>SO_BROADCAST</c>；发送目标由调用方决定，传输层不吞掉取消异常。
/// </summary>
public sealed class UdpDiscoveryTransport : IDiscoveryTransport
{
    private readonly UdpClient _client;
    private int _disposed;

    /// <summary>创建传输并开启广播；不绑定固定本地端口。</summary>
    /// <exception cref="SocketException">创建套接字或设置 <c>SO_BROADCAST</c> 失败。</exception>
    public UdpDiscoveryTransport()
    {
        _client = new UdpClient(AddressFamily.InterNetwork);
        _client.EnableBroadcast = true;
    }

    /// <summary>发送一帧请求；广播地址要求套接字已开启广播（本实现始终开启）。</summary>
    /// <param name="payload">请求字节。</param>
    /// <param name="target">目标端点。</param>
    /// <param name="broadcast">目标是否为广播地址；本实现的套接字常开广播，两种目标都按端点发送。</param>
    /// <param name="ct">取消令牌；取消时原样抛 <see cref="OperationCanceledException"/>。</param>
    /// <returns>发送完成即结束的任务。</returns>
    /// <exception cref="ObjectDisposedException">传输已释放。</exception>
    /// <exception cref="SocketException">套接字发送失败，由调用方决定是否降级。</exception>
    public async ValueTask SendAsync(ReadOnlyMemory<byte> payload, IPEndPoint target, bool broadcast, CancellationToken ct)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        ArgumentNullException.ThrowIfNull(target);
        _ = broadcast;
        await _client.SendAsync(payload, target, ct).ConfigureAwait(false);
    }

    /// <summary>接收一帧数据报。</summary>
    /// <param name="ct">取消令牌；窗口到点时由调用方取消。</param>
    /// <returns>收到的一帧；本实现不会返回 <c>null</c>，窗口结束表现为取消异常。</returns>
    /// <exception cref="ObjectDisposedException">传输已释放。</exception>
    /// <exception cref="OperationCanceledException"><paramref name="ct"/> 已取消。</exception>
    /// <exception cref="SocketException">套接字接收失败（例如 ICMP 端口不可达），由调用方决定是否结束窗口。</exception>
    public async ValueTask<DiscoveryDatagram?> ReceiveAsync(CancellationToken ct)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        UdpReceiveResult result = await _client.ReceiveAsync(ct).ConfigureAwait(false);
        return new DiscoveryDatagram(result.RemoteEndPoint, result.Buffer);
    }

    /// <summary>释放套接字；可重复调用。</summary>
    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        _client.Dispose();
    }
}
