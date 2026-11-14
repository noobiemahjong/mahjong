using Mahjong.Core.Content;
using Mahjong.Core.Protocol;

namespace Mahjong.Client.Network;

/// <summary>
/// 对局期连接与渲染上下文的单口（T-2c §4 D5）：大厅在 <c>LobbyChanged(Playing)</c> 时用
/// <see cref="Take"/> 把已握手连接移交过来，<c>LanGame</c> 只经 <see cref="Current"/> 取它。
/// 五个字段都是对局侧的只读输入：连接、座位、tick 率、内容目录与握手结果；
/// 移交后大厅不再订阅事件、不再 Ack，连接的生命周期归本类，<see cref="Dispose"/> 关闭它。
/// </summary>
public sealed class LanMatch : IDisposable
{
    private static LanMatch? s_current;

    private int _disposed;

    /// <summary>由 <see cref="Take"/> 创建；外部不直接构造。</summary>
    /// <param name="connection">已从大厅移交的连接。</param>
    /// <param name="selfSeat">本连接座位 0–3。</param>
    /// <param name="tickRate">逻辑 tick 频率。</param>
    /// <param name="content">进程级内容目录。</param>
    /// <param name="welcome">握手结果。</param>
    private LanMatch(
        LanConnection connection,
        byte selfSeat,
        int tickRate,
        ContentCatalog content,
        WelcomeMessage welcome)
    {
        Connection = connection;
        SelfSeat = selfSeat;
        TickRate = tickRate;
        Content = content;
        Welcome = welcome;
    }

    /// <summary>对局连接；读循环已在大厅阶段启动，移交后继续。</summary>
    public LanConnection Connection { get; }

    /// <summary>本连接座位 0–3；观战（255）不进对局场景。</summary>
    public byte SelfSeat { get; }

    /// <summary>逻辑 tick 频率（Welcome 的 tickRate）。</summary>
    public int TickRate { get; }

    /// <summary>进程级内容目录：渲染与握手哈希共用同一份。</summary>
    public ContentCatalog Content { get; }

    /// <summary>握手结果；<c>playerToken</c> 供 T-3 重连，不落盘。</summary>
    public WelcomeMessage Welcome { get; }

    /// <summary>当前对局；未开局或已释放时为 null。</summary>
    public static LanMatch? Current => Volatile.Read(ref s_current);

    /// <summary>
    /// 从大厅移交连接并设为 <see cref="Current"/>；上一场对局（若有）随即释放。
    /// 大厅必须已完成握手且带内容目录，否则抛异常且不移交。
    /// </summary>
    /// <param name="lobby">已完成 <c>Welcome</c> 的大厅实例；移交后其 <c>Detach</c> 停订阅、不关连接。</param>
    /// <returns>新的对局上下文。</returns>
    /// <exception cref="ArgumentNullException"><paramref name="lobby"/> 为 null。</exception>
    /// <exception cref="InvalidOperationException">大厅未带内容目录或尚未完成握手。</exception>
    public static LanMatch Take(NetworkLobby lobby)
    {
        ArgumentNullException.ThrowIfNull(lobby);

        ContentCatalog content = lobby.Content
            ?? throw new InvalidOperationException("大厅未携带内容目录，无法移交对局。");
        WelcomeMessage welcome = lobby.Welcome
            ?? throw new InvalidOperationException("大厅尚未完成握手，无法移交对局。");
        LanConnection connection = lobby.Detach();

        var match = new LanMatch(connection, welcome.SelfSeat, welcome.TickRate, content, welcome);
        LanMatch? previous = Interlocked.Exchange(ref s_current, match);
        previous?.Dispose();
        return match;
    }

    /// <summary>释放对局：清空 <see cref="Current"/>（仍是本实例时）并关闭连接；可重复调用。</summary>
    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        Interlocked.CompareExchange(ref s_current, null, this);
        _ = DisposeConnectionAsync();
    }

    /// <summary>异步收尾连接：Godot 主线程不阻塞等网络任务。</summary>
    /// <returns>收尾任务。</returns>
    private async Task DisposeConnectionAsync()
    {
        try
        {
            await Connection.DisposeAsync().ConfigureAwait(false);
        }
        catch (ObjectDisposedException)
        {
        }
        catch (OperationCanceledException)
        {
        }
    }
}
