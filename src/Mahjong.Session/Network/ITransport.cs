using System.Net;

namespace Mahjong.Session.Network;

/// <summary>
/// 传输抽象：监听侧 <see cref="Bind"/>/<see cref="AcceptAsync"/>，客户端侧 <see cref="ConnectAsync"/>。
/// 实现负责套接字与帧边界，握手、超时与拒绝链由宿主与握手处理器施加；换实现不换抽象。
/// </summary>
public interface ITransport : IAsyncDisposable
{
    /// <summary>监听端点；绑定前访问抛 <see cref="InvalidOperationException"/>。</summary>
    EndPoint LocalEndPoint { get; }

    /// <summary>绑定并开始监听。</summary>
    /// <param name="endPoint">监听端点；端口 0 表示由系统分配。</param>
    /// <exception cref="ArgumentNullException"><paramref name="endPoint"/> 为 null。</exception>
    /// <exception cref="InvalidOperationException">已经绑定过。</exception>
    void Bind(IPEndPoint endPoint);

    /// <summary>接受一条入站连接；返回未握手的连接，读循环由宿主启动。</summary>
    /// <param name="cancellationToken">取消令牌；取消时抛 <see cref="OperationCanceledException"/>。</param>
    /// <returns>已连接但尚未握手的连接。</returns>
    ValueTask<IConnection> AcceptAsync(CancellationToken cancellationToken);

    /// <summary>按端点建立出站连接，超过 <paramref name="timeout"/> 视为失败。</summary>
    /// <param name="endPoint">目标端点。</param>
    /// <param name="timeout">连接超时；多端点逐个尝试时由调用方给单端点超时。</param>
    /// <param name="cancellationToken">取消令牌。</param>
    /// <returns>已连接但尚未握手的连接。</returns>
    /// <exception cref="TimeoutException">超过 <paramref name="timeout"/> 未连上。</exception>
    ValueTask<IConnection> ConnectAsync(IPEndPoint endPoint, TimeSpan timeout, CancellationToken cancellationToken);
}
