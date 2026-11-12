using System.Net;
using System.Net.Sockets;

namespace Mahjong.Session.Network;

/// <summary>
/// TCP 传输实现：一个监听器承担房主侧的绑定与接受，客户端连接按需创建。
/// 只做套接字与帧边界，不做握手、不读时钟；<see cref="ConnectAsync"/> 的超时是真实计时器，
/// 因为它是客户端加入流程的单端点超时（protocol §3），不参与会话推进。
/// </summary>
public sealed class TcpTransport : ITransport
{
    /// <summary>接受轮询的等待上限（微秒）：决定取消生效的粒度，不影响已排队连接的处理延迟。</summary>
    private const int AcceptPollMicroseconds = 15_000;

    private TcpListener? _listener;
    private int _disposed;

    /// <summary>监听端点；绑定前访问抛 <see cref="InvalidOperationException"/>。</summary>
    public EndPoint LocalEndPoint =>
        _listener?.LocalEndpoint ?? throw new InvalidOperationException("传输尚未绑定。");

    /// <summary>绑定并开始监听；端口 0 表示由系统分配。</summary>
    /// <param name="endPoint">监听端点。</param>
    /// <exception cref="ArgumentNullException"><paramref name="endPoint"/> 为 null。</exception>
    /// <exception cref="ObjectDisposedException">传输已释放。</exception>
    /// <exception cref="InvalidOperationException">已经绑定过。</exception>
    /// <exception cref="SocketException">绑定或监听失败（端口被占用等）。</exception>
    public void Bind(IPEndPoint endPoint)
    {
        ArgumentNullException.ThrowIfNull(endPoint);
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        if (_listener is not null)
        {
            throw new InvalidOperationException("传输已绑定。");
        }

        TcpListener listener = new(endPoint);
        listener.Start();
        _listener = listener;
    }

    /// <summary>
    /// 接受一条入站连接。用 <see cref="Socket.Poll"/> + 同步 <c>Accept</c> 轮询实现，不在监听 socket 上挂起
    /// <c>AcceptEx</c>：关闭监听 socket 时内核会把排队连接复位，而中止挂起的 <c>AcceptTcpClientAsync</c>
    /// 会留下无人认领的 established 连接（本机回环可复现）。取消在 <see cref="AcceptPollMicroseconds"/>
    /// 内生效；本方法会阻塞调用线程，只供宿主的接受循环线程调用。
    /// </summary>
    /// <param name="cancellationToken">取消令牌；关闭宿主时取消。</param>
    /// <returns>未握手的连接。</returns>
    /// <exception cref="ObjectDisposedException">传输已释放或监听器已关闭。</exception>
    /// <exception cref="InvalidOperationException">尚未绑定。</exception>
    /// <exception cref="OperationCanceledException"><paramref name="cancellationToken"/> 已取消。</exception>
    public ValueTask<IConnection> AcceptAsync(CancellationToken cancellationToken)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        TcpListener listener = _listener ?? throw new InvalidOperationException("传输尚未绑定。");
        Socket server = listener.Server;

        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                if (!server.Poll(AcceptPollMicroseconds, SelectMode.SelectRead))
                {
                    continue;
                }

                TcpClient client = listener.AcceptTcpClient();
                return new ValueTask<IConnection>(new TcpConnection(client));
            }
            catch (SocketException) when (
                !cancellationToken.IsCancellationRequested && Volatile.Read(ref _disposed) == 0)
            {
                // 排队连接在对端中止握手后失效：监听 socket 仍可用，继续等下一个。
            }
        }
    }

    /// <summary>按端点建立出站连接；多端点逐个尝试时由调用方施加单端点超时。</summary>
    /// <param name="endPoint">目标端点。</param>
    /// <param name="timeout">连接超时，必须为正。</param>
    /// <param name="cancellationToken">取消令牌。</param>
    /// <returns>未握手的连接。</returns>
    /// <exception cref="TimeoutException">超过 <paramref name="timeout"/> 未连上。</exception>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="timeout"/> 不为正。</exception>
    /// <exception cref="SocketException">连接失败（拒绝、不可达等）。</exception>
    public async ValueTask<IConnection> ConnectAsync(IPEndPoint endPoint, TimeSpan timeout, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(endPoint);
        if (timeout <= TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(nameof(timeout), timeout, "连接超时必须为正。");
        }

        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        TcpClient client = new(endPoint.AddressFamily);
        using CancellationTokenSource deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(timeout);
        try
        {
            await client.ConnectAsync(endPoint, deadline.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            client.Dispose();
            throw new TimeoutException($"连接 {endPoint} 超过 {timeout.TotalSeconds:0.###} 秒。");
        }
        catch
        {
            client.Dispose();
            throw;
        }

        return new TcpConnection(client);
    }

    /// <summary>停止监听并释放监听器；可重复调用。</summary>
    public ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return ValueTask.CompletedTask;
        }

        TcpListener? listener = _listener;
        _listener = null;
        listener?.Stop();
        return ValueTask.CompletedTask;
    }
}
