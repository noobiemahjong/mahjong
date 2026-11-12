namespace Mahjong.Session.Network;

/// <summary>
/// 一个观战槽位的快照。观战不占四座、不进 <see cref="SessionConfig"/>、不参与超时与结算（T-4 §1）。
/// </summary>
/// <param name="Id">目录分配的槽位号，从 1 单调增、释放后不复用（1–254）。</param>
/// <param name="ConnectionId">宿主连接表分配的唯一连接号；目录只记录。</param>
/// <param name="JoinTick">接入时刻的会话 tick；大厅态取 0。</param>
/// <param name="Omniscient">是否全知观战；取握手时的宿主设置。</param>
public readonly record struct SpectatorSlot(byte Id, long ConnectionId, long JoinTick, bool Omniscient);

/// <summary>观战槽位释放原因：只供调用方记录，目录不保存。</summary>
public enum SpectatorLeaveReason : byte
{
    /// <summary>连接断开。</summary>
    Disconnected = 0,

    /// <summary>宿主停止。</summary>
    HostStopped = 1,

    /// <summary>房间转 Closed（含 <c>GameEnded</c> 后关房）。</summary>
    RoomClosed = 2,
}

/// <summary>
/// 观战槽位目录：上限初值取宿主选项 <see cref="TcpSessionHostOptions.SpectatorLimit"/>，Waiting 期可由宿主调到 0–254（T-4 §1/§6）。
/// <c>Id</c> 由目录从 1 单调分配、释放后不复用；连接号由宿主 Pump 分配，这里只记录。
/// 只在宿主 Pump 线程增删与遍历，不加锁。
/// </summary>
public sealed class SpectatorDirectory
{
    /// <summary>观战上限的最大取值（<c>Id</c> 为 <see cref="byte"/>，255 不可达）；公开契约只按 T-4 §1。</summary>
    internal const int MaxLimit = 254;

    private const byte MaxId = MaxLimit;

    private readonly Dictionary<long, SpectatorSlot> _slots = [];
    private int _limit;
    private int _nextId = 1;

    /// <summary>创建目录。</summary>
    /// <param name="limit">观战上限：0 表示关闭观战；取值 0–254。</param>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="limit"/> 不在 0–254。</exception>
    public SpectatorDirectory(int limit)
    {
        ValidateLimit(limit);
        _limit = limit;
    }

    /// <summary>当前观战数；与玩家数独立计数。</summary>
    public int Count => _slots.Count;

    /// <summary>
    /// 登记一个观战连接；<c>Count &gt;= Limit</c>（<c>Limit = 0</c> 恒拒）、重复连接号或槽位号耗尽时返回 false。
    /// 降限不驱逐已有槽位，故降限后 <c>Count</c> 可能大于 <c>Limit</c>（T-4 §6）。
    /// </summary>
    /// <param name="connectionId">宿主分配的连接号，必须为正。</param>
    /// <param name="joinTick">接入时刻的会话 tick；大厅态为 0，不得为负。</param>
    /// <param name="omniscient">是否全知观战。</param>
    /// <param name="slot">成功时为新建槽位。</param>
    /// <returns>已登记返回 true。</returns>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="connectionId"/> 不为正，或 <paramref name="joinTick"/> 为负。</exception>
    public bool TryAdd(long connectionId, long joinTick, bool omniscient, out SpectatorSlot slot)
    {
        slot = default;
        if (connectionId <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(connectionId), connectionId, "连接号必须为正。");
        }

        if (joinTick < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(joinTick), joinTick, "joinTick 不得为负。");
        }

        if (_slots.Count >= _limit || _slots.ContainsKey(connectionId))
        {
            return false;
        }

        if (!TryAllocateId(out byte id))
        {
            return false;
        }

        slot = new SpectatorSlot(id, connectionId, joinTick, omniscient);
        _slots.Add(connectionId, slot);
        return true;
    }

    /// <summary>释放一个观战槽位。</summary>
    /// <param name="connectionId">要释放的连接号。</param>
    /// <param name="reason">释放原因；目录不保存，由调用方记录。</param>
    /// <param name="slot">成功时为被释放的槽位。</param>
    /// <returns>该连接号在目录中返回 true。</returns>
    public bool TryRemove(long connectionId, SpectatorLeaveReason reason, out SpectatorSlot slot)
    {
        _ = reason;
        return _slots.Remove(connectionId, out slot);
    }

    /// <summary>按槽位号升序快照全部观战槽位；无观战时为空列表。</summary>
    /// <returns>只读快照，调用方不能修改内部状态。</returns>
    public IReadOnlyList<SpectatorSlot> Snapshot()
    {
        if (_slots.Count == 0)
        {
            return Array.Empty<SpectatorSlot>();
        }

        SpectatorSlot[] ordered = [.. _slots.Values];
        Array.Sort(ordered, static (left, right) => left.Id.CompareTo(right.Id));
        return Array.AsReadOnly(ordered);
    }

    /// <summary>
    /// 调整观战上限：接受 0–254 任意值、不驱逐已有槽位；降限只影响此后 <see cref="TryAdd"/>（T-4 §6）。
    /// <c>0</c> 关闭观战：已在房内的观战保留到该连接断开或房间转 <c>Closed</c>。
    /// 公开面仍按 T-4 §1 的 ctor/Count/TryAdd/TryRemove/Snapshot，本方法只给宿主接线。
    /// </summary>
    /// <param name="limit">新的上限 0–254。</param>
    /// <returns>参数合法即返回 true。</returns>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="limit"/> 不在 0–254。</exception>
    internal bool TrySetLimit(int limit)
    {
        ValidateLimit(limit);
        _limit = limit;
        return true;
    }

    private static void ValidateLimit(int limit)
    {
        if (limit is < 0 or > MaxLimit)
        {
            throw new ArgumentOutOfRangeException(nameof(limit), limit, $"观战上限必须在 0–{MaxLimit}。");
        }
    }

    /// <summary>分配槽位号：先单调递增；1–254 用尽后回收最小空闲位，绝不在用时重号。</summary>
    private bool TryAllocateId(out byte id)
    {
        for (int candidate = _nextId; candidate <= MaxId; candidate++)
        {
            if (!IsIdInUse((byte)candidate))
            {
                _nextId = candidate + 1;
                id = (byte)candidate;
                return true;
            }
        }

        for (int candidate = 1; candidate < _nextId && candidate <= MaxId; candidate++)
        {
            if (!IsIdInUse((byte)candidate))
            {
                id = (byte)candidate;
                return true;
            }
        }

        id = 0;
        return false;
    }

    private bool IsIdInUse(byte id)
    {
        foreach (SpectatorSlot slot in _slots.Values)
        {
            if (slot.Id == id)
            {
                return true;
            }
        }

        return false;
    }
}
