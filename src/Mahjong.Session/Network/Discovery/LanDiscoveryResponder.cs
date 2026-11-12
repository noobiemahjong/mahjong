using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;

namespace Mahjong.Session.Network.Discovery;

/// <summary>
/// 单个房间的发现应答服务：绑定 <see cref="IPAddress.Any"/> 的 UDP 端口，校验请求后按抖动延迟单播回显。
/// 一个实例只服务一个 <see cref="IRoomAdvertisement"/>；同机多房需要多个实例并使用不同发现端口。
/// </summary>
public sealed class LanDiscoveryResponder : IDisposable
{
    /// <summary>默认发现端口；数值的唯一定义在 <see cref="DiscoveryOptions.DefaultDiscoveryPort"/>。</summary>
    public const int DefaultDiscoveryPort = DiscoveryOptions.DefaultDiscoveryPort;

    private readonly object _gate = new();
    private readonly int _discoveryPort;
    private readonly IRoomAdvertisement _advertisement;
    private readonly Func<int> _jitterMs;

    private UdpClient? _client;
    private CancellationTokenSource? _cts;
    private bool _disposed;

    /// <summary>创建应答服务；不立即绑定端口，绑定发生在 <see cref="Start"/>。</summary>
    /// <param name="discoveryPort">UDP 发现端口，1-65535。</param>
    /// <param name="advertisement">本实例服务的房间公布面；同一实例只服务一房。</param>
    /// <param name="jitterMs">应答延迟（毫秒）的提供者；省略时使用 <c>RandomNumberGenerator.GetInt32(0, 51)</c>。负值按 0 处理。</param>
    /// <exception cref="ArgumentNullException"><paramref name="advertisement"/> 为 null。</exception>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="discoveryPort"/> 不在 1-65535。</exception>
    public LanDiscoveryResponder(int discoveryPort, IRoomAdvertisement advertisement, Func<int>? jitterMs = null)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(discoveryPort, 1);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(discoveryPort, 65535);
        ArgumentNullException.ThrowIfNull(advertisement);

        _discoveryPort = discoveryPort;
        _advertisement = advertisement;
        _jitterMs = jitterMs ?? DefaultJitterMs;
    }

    /// <summary>校验房间公布面并绑定端口，然后启动后台接收循环。</summary>
    /// <returns>已开始监听返回 <c>Started=true</c>；端口占用、地址不可用或权限不足返回对应分类。</returns>
    /// <exception cref="ObjectDisposedException">实例已释放。</exception>
    /// <exception cref="ArgumentException">房间名或房主名超过 255 字节、内容哈希不是 32 字节，或 players 大于 maxPlayers。</exception>
    /// <exception cref="ArgumentOutOfRangeException">tickRate 为 0，或房间码既非空串也非 6 个 0x20-0x7E 字符。</exception>
    public DiscoveryStartResult Start()
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed), this);
        DiscoveryMessage.ValidateAdvertisement(_advertisement);

        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (_client is not null)
            {
                return new DiscoveryStartResult(true, DiscoveryStartError.None);
            }

            UdpClient client;
            try
            {
                client = new UdpClient(new IPEndPoint(IPAddress.Any, _discoveryPort));
            }
            catch (SocketException exception)
            {
                return new DiscoveryStartResult(false, MapSocketError(exception));
            }

            CancellationTokenSource cts = new();
            _client = client;
            _cts = cts;
            _ = ReceiveLoopAsync(client, cts);
            return new DiscoveryStartResult(true, DiscoveryStartError.None);
        }
    }

    /// <summary>停止监听并释放套接字；可重复调用，未启动时无操作。</summary>
    public void Stop()
    {
        lock (_gate)
        {
            StopCore();
        }
    }

    /// <summary>停止监听并标记实例已释放；可重复调用。</summary>
    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            StopCore();
        }
    }

    private static int DefaultJitterMs() => RandomNumberGenerator.GetInt32(0, 51);

    private static DiscoveryStartError MapSocketError(SocketException exception) => exception.SocketErrorCode switch
    {
        SocketError.AddressAlreadyInUse => DiscoveryStartError.PortInUse,
        SocketError.AccessDenied => DiscoveryStartError.AccessDenied,
        SocketError.AddressNotAvailable => DiscoveryStartError.AddressUnavailable,
        SocketError.AddressFamilyNotSupported => DiscoveryStartError.AddressUnavailable,
        SocketError.OperationNotSupported => DiscoveryStartError.AddressUnavailable,
        SocketError.InvalidArgument => DiscoveryStartError.AddressUnavailable,
        _ => DiscoveryStartError.AddressUnavailable,
    };

    private void StopCore()
    {
        CancellationTokenSource? cts = _cts;
        UdpClient? client = _client;
        _cts = null;
        _client = null;

        try
        {
            cts?.Cancel();
        }
        catch (ObjectDisposedException)
        {
        }

        client?.Dispose();
    }

    private async Task ReceiveLoopAsync(UdpClient client, CancellationTokenSource cts)
    {
        try
        {
            while (!cts.IsCancellationRequested)
            {
                UdpReceiveResult result;
                try
                {
                    result = await client.ReceiveAsync(cts.Token).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    break;
                }
                catch (ObjectDisposedException)
                {
                    break;
                }
                catch (SocketException)
                {
                    break;
                }

                if (!DiscoveryMessage.TryParseRequest(result.Buffer, out uint nonce))
                {
                    continue;
                }

                await RespondAsync(client, result.RemoteEndPoint, nonce, cts.Token).ConfigureAwait(false);
            }
        }
        finally
        {
            cts.Dispose();
        }
    }

    private async Task RespondAsync(UdpClient client, IPEndPoint from, uint nonce, CancellationToken ct)
    {
        try
        {
            int delay = _jitterMs();
            if (delay > 0)
            {
                await Task.Delay(delay, ct).ConfigureAwait(false);
            }

            byte[] response = DiscoveryMessage.EncodeResponse(nonce, _advertisement);
            await client.SendAsync(response, from, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
        }
        catch (ObjectDisposedException)
        {
        }
        catch (SocketException)
        {
        }
        catch (ArgumentException)
        {
        }
    }
}
