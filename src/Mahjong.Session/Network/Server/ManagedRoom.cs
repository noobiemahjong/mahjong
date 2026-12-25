using System.Security.Cryptography;
using System.Text;
using Mahjong.Core.Rules;

namespace Mahjong.Session.Network;

/// <summary>
/// 由 <see cref="RoomManager"/> 托管的单个公网房间实例，封装元信息、<see cref="TcpSessionHost"/> 与生命周期状态。
/// </summary>
public sealed class ManagedRoom
{
    private readonly byte[] _hostTokenBytes;
    private readonly object _stateGate = new();
    private RoomLifecycleState _state = RoomLifecycleState.Created;
    private long _waitingEmptySinceTimestamp = -1;

    internal ManagedRoom(
        string roomCode,
        string name,
        string password,
        int maxPlayers,
        int spectatorLimit,
        MatchRules rules,
        string hostToken,
        TcpSessionHost host,
        long createdTimestamp,
        DateTimeOffset createdAtUtc)
    {
        RoomCode = roomCode;
        Name = name;
        Password = password;
        MaxPlayers = maxPlayers;
        SpectatorLimit = spectatorLimit;
        Rules = rules;
        HostToken = hostToken;
        _hostTokenBytes = Encoding.UTF8.GetBytes(hostToken);
        Host = host;
        CreatedTimestamp = createdTimestamp;
        CreatedAtUtc = createdAtUtc;
    }

    /// <summary>6 位大写房间码。</summary>
    public string RoomCode { get; }

    /// <summary>房间显示名。</summary>
    public string Name { get; }

    /// <summary>房间密码；空串表示无密码。</summary>
    public string Password { get; }

    /// <summary>最大真人座位数（1–4）。</summary>
    public int MaxPlayers { get; }

    /// <summary>观战人数上限。</summary>
    public int SpectatorLimit { get; }

    /// <summary>本房 D29 玩法规则。</summary>
    public MatchRules Rules { get; }

    /// <summary>HTTP 开局鉴权令牌（32B base64url）。</summary>
    public string HostToken { get; }

    /// <summary>房间关联的无监听端口 <see cref="TcpSessionHost"/>，由多房间单泵线程推进。</summary>
    public TcpSessionHost Host { get; }

    /// <summary>创建时刻的 <see cref="TimeProvider.GetTimestamp"/>。</summary>
    internal long CreatedTimestamp { get; }

    /// <summary>创建时刻（UTC）。</summary>
    public DateTimeOffset CreatedAtUtc { get; }

    /// <summary>当前生命周期状态（线程安全）。</summary>
    public RoomLifecycleState State
    {
        get
        {
            lock (_stateGate)
            {
                return _state;
            }
        }
        internal set
        {
            lock (_stateGate)
            {
                _state = value;
            }
        }
    }

    internal long WaitingEmptySinceTimestamp
    {
        get
        {
            lock (_stateGate)
            {
                return _waitingEmptySinceTimestamp;
            }
        }
        set
        {
            lock (_stateGate)
            {
                _waitingEmptySinceTimestamp = value;
            }
        }
    }

    /// <summary>常量时间比对 <paramref name="candidate"/> 与本房 <see cref="HostToken"/>。</summary>
    public bool MatchesHostToken(string? candidate)
    {
        if (string.IsNullOrEmpty(candidate))
        {
            return false;
        }

        byte[] candidateBytes = Encoding.UTF8.GetBytes(candidate);
        return candidateBytes.Length == _hostTokenBytes.Length
            && CryptographicOperations.FixedTimeEquals(candidateBytes, _hostTokenBytes);
    }

    /// <summary>生成对外只读摘要。</summary>
    public RoomSummary ToSummary()
    {
        LobbyStatePayload lobby = Host.LobbySnapshot;
        int players = Math.Max(lobby.Players, Host.ConnectedHumanCount);
        return new RoomSummary(
            RoomCode,
            Name,
            State,
            players,
            MaxPlayers,
            Host.ConnectedSpectatorCount,
            Password.Length > 0,
            Rules,
            CreatedAtUtc);
    }
}
