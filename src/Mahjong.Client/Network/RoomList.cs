using System.Buffers.Binary;
using System.Globalization;
using System.Net;
using Godot;
using Mahjong.Client.Audio;
using Mahjong.Client.Settings;
using Mahjong.Client.UI;
using Mahjong.Client.View;
using Mahjong.Core.Content;
using Mahjong.Core.Crypto;
using Mahjong.Session.Network.Discovery;

namespace Mahjong.Client.Network;

/// <summary>
/// 局域网房间列表占位界面：自动与手动触发发现，按房间身份（无 16 字节 roomId 时回退主端点）合并行并在 10 秒后移除过期行，
/// 手动 IPv4 输入合成 <see cref="RoomCandidate"/>，连接意图经 <see cref="JoinRequested"/> 交给 T-2 的大厅层。
/// 刷新在工作线程上等待发现结果，节点更新一律经主线程的延迟调用回写。
/// </summary>
public partial class RoomList : Control
{
    private const string RecentPath = "user://lan-recent.txt";
    private const string RowScenePath = "res://Network/RoomRow.tscn";
    private const string EmptyHintText = "暂未发现局域网房间";
    private const string ConnectingText = "连接中…";
    private const int RecentLimit = 8;
    private const double AutoRefreshIntervalSeconds = 2.0;
    private static readonly TimeSpan RowLifetime = TimeSpan.FromSeconds(10);

    private readonly Dictionary<RoomRowKey, RowEntry> _rows = [];
    private readonly List<RecentRoom> _recent = [];
    // 生产默认只探网卡广播；同机联调由宿主显式开启回环探测。
    // 延迟到首次刷新时传入 Startup.Content.ContentHash，避免在安卓 AOT 下回退到 ContentPaths.Resolve()。
    private LanDiscoveryClient? _client;
    private int _clientDiscoveryPort;

    private Label _title = null!;
    private Button _refreshButton = null!;
    private VBoxContainer _rowsContainer = null!;
    private Control _emptyStateBox = null!;
    private Label _emptyHint = null!;
    private LineEdit _manualIp = null!;
    private LineEdit _manualPort = null!;
    private LineEdit _password = null!;
    private Button _connectButton = null!;
    private Label _errorLine = null!;
    private ConnectingOverlay _connectingOverlay = null!;
    private TextureRect _background = null!;
    private SafeAreaContainer _safeArea = null!;
    private Control _header = null!;

    private CancellationTokenSource? _refreshSource;
    private IReadOnlyList<RoomCandidate>? _pendingSnapshot;
    private string? _pendingError;
    private PackedScene? _rowScene;
    private bool _refreshing;
    private bool _connecting;
    private bool _disposed;
    private double _autoRefreshElapsed;

    /// <summary>
    /// 用户确认连接时触发：第一参为发现或手动合成的候选，第二参为密码输入框内容（未填为空串）。
    /// 订阅方负责真正的 TCP 握手；T-1 只到「连接中…」状态。
    /// </summary>
    public event Action<RoomCandidate, string>? JoinRequested;

    /// <summary>
    /// 行内「观战」被点：第一参为候选，第二参为密码输入框内容；订阅方以观战角色（<c>HandshakeRoles.Spectator</c>，值 1）
    /// 走同一加入路径（只到大厅，画面归 T-4）。
    /// 与 <see cref="JoinRequested"/> 分开是因为角色不同：大厅实例的角色决定 Hello 与 `LAN JOINED` 的座位值。
    /// </summary>
    public event Action<RoomCandidate, string>? JoinSpectateRequested;

    /// <summary>装配节点、接原生信号、读取最近连接并自动刷新一次。</summary>
    public override void _Ready()
    {
        UiFont.Apply(this);
        _background = GetNode<TextureRect>("%Background");
        _safeArea = GetNode<SafeAreaContainer>("%SafeArea");
        _header = GetNode<Control>("%Header");
        _title = GetNode<Label>("%Title");
        _refreshButton = GetNode<Button>("%RefreshButton");
        _rowsContainer = GetNode<VBoxContainer>("%Rows");
        _emptyStateBox = GetNode<Control>("%EmptyStateBox");
        _emptyHint = GetNode<Label>("%EmptyHint");
        _manualIp = GetNode<LineEdit>("%ManualIp");
        _manualPort = GetNode<LineEdit>("%ManualPort");
        _password = GetNode<LineEdit>("%Password");
        _connectButton = GetNode<Button>("%ConnectButton");
        _errorLine = GetNode<Label>("%ErrorLine");
        _connectingOverlay = GetNode<ConnectingOverlay>("%ConnectingOverlay");

        _title.Text = "局域网房间";
        _emptyHint.Text = EmptyHintText;
        _emptyStateBox.Visible = true;
        _errorLine.Text = string.Empty;
        _connectButton.Disabled = false;

        _refreshButton.Pressed += OnRefreshPressed;
        _connectButton.Pressed += OnConnectPressed;

        LoadRecent();
        _ = RefreshAsync(isManual: false);
    }

    public override void _Process(double delta)
    {
        if (_disposed || !IsVisibleInTree() || _refreshing || _connecting)
        {
            return;
        }

        _autoRefreshElapsed += delta;
        if (_autoRefreshElapsed >= AutoRefreshIntervalSeconds)
        {
            _autoRefreshElapsed = 0;
            _ = RefreshAsync(isManual: false);
        }
    }

    /// <summary>嵌入在大厅外壳内时隐藏重复背景、外层安全区边距与内层标题栏；单独打开场景时保留完整视觉壳。</summary>
    public void SetEmbeddedMode(bool embedded)
    {
        if (GodotObject.IsInstanceValid(_background))
        {
            _background.Visible = !embedded;
        }

        if (GodotObject.IsInstanceValid(_header))
        {
            _header.Visible = !embedded;
        }

        if (GodotObject.IsInstanceValid(_safeArea))
        {
            _safeArea.ApplyDisplayInsets = !embedded;
            _safeArea.BaseLeft = embedded ? 0 : 28;
            _safeArea.BaseTop = embedded ? 0 : 20;
            _safeArea.BaseRight = embedded ? 0 : 28;
            _safeArea.BaseBottom = embedded ? 0 : 20;
            _safeArea.ApplySafeArea();
        }
    }

    /// <summary>供宿主标题栏统一刷新按钮触发一次局域网房间刷新。</summary>
    public void TriggerRefresh() => OnRefreshPressed();

    /// <summary>取消进行中的刷新并释放发现客户端；场景销毁后不再更新节点。</summary>
    public override void _ExitTree()
    {
        _disposed = true;
        CancellationTokenSource? source = _refreshSource;
        _refreshSource = null;
        if (source is not null)
        {
            source.Cancel();
            source.Dispose();
        }

        _client?.Dispose();
        _client = null;
    }

    /// <summary>
    /// 连接结果回写（T-2 大厅层调用）：恢复「连接」按钮，Welcome 显示已加入，Reject 写原因。
    /// </summary>
    /// <param name="welcome">是否收到 Welcome。</param>
    /// <param name="reason">拒绝原因；为空时用通用文案。</param>
    public void OnConnectResult(bool welcome, string? reason)
    {
        _connecting = false;
        if (!_disposed && GodotObject.IsInstanceValid(_connectingOverlay))
        {
            _connectingOverlay.HideConnecting();
        }

        if (!_disposed && GodotObject.IsInstanceValid(_connectButton))
        {
            _connectButton.Disabled = false;
        }

        if (_disposed || !GodotObject.IsInstanceValid(_errorLine))
        {
            return;
        }

        if (welcome)
        {
            _errorLine.Text = "已加入房间";
            return;
        }

        _errorLine.Text = string.IsNullOrWhiteSpace(reason) ? "连接被拒绝" : reason;
    }

    /// <summary>
    /// 复位「连接中」并恢复「连接」按钮：大厅换角色或摘除列表订阅后没有订阅者回写连接结果，
    /// 停在连接中会把行「加入 / 观战」与手动 IP 连接一起冻住直到重启。
    /// </summary>
    public void ResetConnection()
    {
        _connecting = false;
        if (_disposed)
        {
            return;
        }

        if (GodotObject.IsInstanceValid(_connectingOverlay))
        {
            _connectingOverlay.HideConnecting();
        }

        if (GodotObject.IsInstanceValid(_connectButton))
        {
            _connectButton.Disabled = false;
        }

        if (GodotObject.IsInstanceValid(_errorLine) && _errorLine.Text == ConnectingText)
        {
            _errorLine.Text = string.Empty;
        }
    }

    private void OnRefreshPressed()
    {
        AudioManager.Instance?.PlaySfx(SfxKind.Button);
        _ = RefreshAsync(isManual: true);
    }

    /// <summary>点「连接」：校验手动 IPv4 与端口，合法才合成候选并进入连接中状态。</summary>
    private void OnConnectPressed()
    {
        AudioManager.Instance?.PlaySfx(SfxKind.Button);
        if (_connecting)
        {
            return;
        }

        string ipText = _manualIp.Text.Trim();
        string portText = _manualPort.Text.Trim();

        if (!TryParseIPv4(ipText, out IPAddress address))
        {
            _errorLine.Text = "IP 地址无效：请输入四段 IPv4";
            return;
        }

        if (!TryParsePort(portText, out int port))
        {
            _errorLine.Text = "端口无效：请输入 1-65535";
            return;
        }

        RoomCandidate candidate = CreateManualCandidate(address, port, _password.Text.Length > 0);
        BeginConnect(candidate, _password.Text);
    }

    private async Task RefreshAsync(bool isManual = false)
    {
        if (_refreshing || _disposed)
        {
            return;
        }

        _autoRefreshElapsed = 0;
        _refreshing = true;
        if (isManual)
        {
            _refreshButton.Disabled = true;
        }

        CancellationTokenSource source = new();
        _refreshSource = source;

        try
        {
            int discoveryPort = ClientSettings.Current.LanDiscoveryPort;
            if (_client is null || _clientDiscoveryPort != discoveryPort)
            {
                _client?.Dispose();
                _client = new LanDiscoveryClient(
                    new DiscoveryOptions { DiscoveryPort = discoveryPort, ProbeLoopback = false },
                    localContentHash: Startup.Content.ContentHash);
                _clientDiscoveryPort = discoveryPort;
            }

            IReadOnlyList<RoomCandidate> candidates =
                await _client.RefreshAsync(source.Token).ConfigureAwait(true);
            _pendingSnapshot = candidates;
            PostToMainThread(ApplyPendingSnapshot);
        }
        catch (OperationCanceledException) when (source.IsCancellationRequested)
        {
            // 场景退出或新刷新替换旧轮次：静默结束，不清旧行。
        }
        catch (Exception exception)
        {
            _pendingError = "发现失败：" + exception.Message;
            PostToMainThread(ApplyPendingError);
        }
        finally
        {
            _refreshing = false;
            source.Dispose();
            if (ReferenceEquals(_refreshSource, source))
            {
                _refreshSource = null;
            }

            PostToMainThread(FinishRefresh);
        }
    }

    private void ApplyPendingSnapshot()
    {
        if (_disposed)
        {
            return;
        }

        IReadOnlyList<RoomCandidate>? snapshot = _pendingSnapshot;
        _pendingSnapshot = null;
        if (snapshot is null)
        {
            return;
        }

        MergeRows(snapshot);
    }

    private void ApplyPendingError()
    {
        if (_disposed)
        {
            return;
        }

        string? message = _pendingError;
        _pendingError = null;
        if (message is null)
        {
            return;
        }

        _errorLine.Text = message;
    }

    private void FinishRefresh()
    {
        if (_disposed || !GodotObject.IsInstanceValid(_refreshButton))
        {
            return;
        }

        _refreshButton.Disabled = false;
    }

    /// <summary>按行键合并本轮候选：已有行更新，新房间建行，最近一轮未出现且超 10 秒的行移除。</summary>
    private void MergeRows(IReadOnlyList<RoomCandidate> candidates)
    {
        HashSet<RoomRowKey> seen = [];
        foreach (RoomCandidate candidate in candidates)
        {
            RoomRowKey key = RoomRowKey.From(candidate);
            if (!seen.Add(key))
            {
                continue;
            }

            RoomRowModel model = RoomRowModel.FromCandidate(candidate);
            bool canJoinPasswordRoom = candidate.Compatible
                && !candidate.IsPlaying
                && candidate.Players < candidate.MaxPlayers
                && candidate.HasPassword;
            if (_rows.TryGetValue(key, out RowEntry? existing))
            {
                existing.Candidate = candidate;
                existing.Row.Assign(model, candidate.Compatible, canJoinPasswordRoom);
                continue;
            }

            PackedScene? scene = ResolveRowScene();
            if (scene is null)
            {
                _errorLine.Text = "房间行场景缺失";
                return;
            }

            RoomRow row = scene.Instantiate<RoomRow>();
            _rowsContainer.AddChild(row);

            // 行只抛「点了哪个按钮」，候选在点击时按行键取当前值（同一行的候选会随发现轮次更新）。
            RoomRowKey rowKey = key;
            row.JoinPressed += () => OnRowJoinPressed(rowKey);
            row.SpectatePressed += () => OnRowSpectatePressed(rowKey);
            row.Assign(model, candidate.Compatible, canJoinPasswordRoom);
            _rows[key] = new RowEntry(row, candidate);
        }

        List<RoomRowKey> stale = [];
        foreach ((RoomRowKey key, RowEntry entry) in _rows)
        {
            if (seen.Contains(key))
            {
                continue;
            }

            if (TimeProvider.System.GetElapsedTime(entry.Candidate.LastSeenTimestamp) > RowLifetime)
            {
                stale.Add(key);
            }
        }

        foreach (RoomRowKey key in stale)
        {
            _rows[key].Row.QueueFree();
            _rows.Remove(key);
        }

        _emptyStateBox.Visible = _rows.Count == 0;
    }

    private PackedScene? ResolveRowScene()
    {
        _rowScene ??= GD.Load<PackedScene>(RowScenePath);
        return _rowScene;
    }

    private void BeginConnect(RoomCandidate candidate, string password)
    {
        if (_connecting)
        {
            return;
        }

        Action<RoomCandidate, string>? handler = JoinRequested;
        if (handler is null)
        {
            // 没有订阅者就没人回写结果：不进入「连接中」，否则按钮会永久冻结。
            _errorLine.Text = "大厅未就绪，无法加入。";
            return;
        }

        EnterConnecting();
        RecordRecent(candidate);
        handler(candidate, password);
    }

    /// <summary>行「加入」：取该行当前的候选后走与手动 IP 相同的连接流程。</summary>
    /// <param name="key">行键。</param>
    private void OnRowJoinPressed(RoomRowKey key)
    {
        if (!_rows.TryGetValue(key, out RowEntry? entry))
        {
            return;
        }

        if (entry.Candidate.HasPassword && string.IsNullOrEmpty(_password.Text))
        {
            _errorLine.Text = "该房间需要密码，请先在下方输入密码";
            _password.GrabFocus();
            return;
        }

        BeginConnect(entry.Candidate, _password.Text);
    }

    /// <summary>行「观战」：同一连接流程，事件带观战意图（role 由订阅方定）。</summary>
    /// <param name="key">行键。</param>
    private void OnRowSpectatePressed(RoomRowKey key)
    {
        if (_rows.TryGetValue(key, out RowEntry? entry))
        {
            BeginSpectate(entry.Candidate, _password.Text);
        }
    }

    /// <summary>观战意图的公共前置与 <see cref="BeginConnect"/> 一致，只是不改 <c>JoinRequested</c>。</summary>
    /// <param name="candidate">被点的候选。</param>
    /// <param name="password">密码输入框内容。</param>
    private void BeginSpectate(RoomCandidate candidate, string password)
    {
        if (_connecting)
        {
            return;
        }

        Action<RoomCandidate, string>? handler = JoinSpectateRequested;
        if (handler is null)
        {
            // 没有订阅者就没人回写结果：不进入「连接中」，否则按钮会永久冻结。
            _errorLine.Text = "大厅未就绪，无法观战。";
            return;
        }

        RecordRecent(candidate);
        // 换角色会摘除并重挂列表订阅（同时复位「连接中」）：先让订阅方换好，再进入连接中。
        handler(candidate, password);
        EnterConnecting();
    }

    /// <summary>进入「连接中…」：置按钮禁用、显示连接中遮罩并写提示文案；与 <see cref="ResetConnection"/> 成对。</summary>
    private void EnterConnecting()
    {
        _connecting = true;
        _connectButton.Disabled = true;
        _errorLine.Text = ConnectingText;
        if (GodotObject.IsInstanceValid(_connectingOverlay))
        {
            _connectingOverlay.ShowConnecting(ConnectingText);
        }
    }

    /// <summary>
    /// 把手动输入合成为手动候选：端点取输入、房间身份用本机随机 16 字节，版本门控按兼容处理，房间码留空。
    /// 手动候选只有一个端点，与发现侧聚合后的一行/房形状一致；roomId 不展示、不进 Join 报文。
    /// </summary>
    private static RoomCandidate CreateManualCandidate(IPAddress address, int port, bool hasPassword)
    {
        IPEndPoint endPoint = new(address, port);
        return new RoomCandidate(
            endPoint,
            string.Empty,
            "手动连接",
            string.Empty,
            0,
            0,
            (ushort)port,
            Mahjong.Core.Protocol.ProtocolVersion.Value,
            Mahjong.Core.Protocol.RulesVersion.Value,
            ReadOnlyMemory<byte>.Empty,
            0,
            hasPassword,
            false,
            true,
            string.Empty,
            TimeProvider.System.GetTimestamp())
        {
            RoomId = EntropySource.GetBytes(16),
            EndPoints = new[] { endPoint },
        };
    }

    private static bool TryParseIPv4(string text, out IPAddress address)
    {
        address = IPAddress.None;
        string[] parts = text.Split('.');
        if (parts.Length != 4)
        {
            return false;
        }

        byte[] bytes = new byte[4];
        for (int index = 0; index < parts.Length; index++)
        {
            if (!byte.TryParse(parts[index], NumberStyles.None, CultureInfo.InvariantCulture, out bytes[index]))
            {
                return false;
            }
        }

        address = new IPAddress(bytes);
        return true;
    }

    private static bool TryParsePort(string text, out int port)
    {
        port = 0;
        return int.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out port)
            && port is >= 1 and <= 65535;
    }

    private void LoadRecent()
    {
        _recent.Clear();
        try
        {
            if (!Godot.FileAccess.FileExists(RecentPath))
            {
                return;
            }

            using Godot.FileAccess? file = Godot.FileAccess.Open(RecentPath, Godot.FileAccess.ModeFlags.Read);
            if (file is null)
            {
                return;
            }

            string content = file.GetAsText();
            foreach (string rawLine in content.Split('\n'))
            {
                string line = rawLine.TrimEnd('\r');
                if (line.Length == 0)
                {
                    continue;
                }

                string[] columns = line.Split('\t');
                if (columns.Length != 3)
                {
                    continue;
                }

                if (!long.TryParse(columns[2], NumberStyles.Integer, CultureInfo.InvariantCulture, out long usedAt))
                {
                    continue;
                }

                AddRecent(new RecentRoom(columns[0], columns[1], usedAt));
            }
        }
        catch (Exception)
        {
            // 最近连接读写失败静默；不阻断列表与连接。
            _recent.Clear();
        }
    }

    private void RecordRecent(RoomCandidate candidate)
    {
        AddRecent(new RecentRoom(
            FormatEndPoint(candidate.EndPoint),
            candidate.RoomName,
            DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()));
        SaveRecent();
    }

    private void AddRecent(RecentRoom entry)
    {
        _recent.RemoveAll(item => string.Equals(item.EndPoint, entry.EndPoint, StringComparison.Ordinal));
        _recent.Add(entry);
        _recent.Sort(static (left, right) => right.UsedAtUnixMs.CompareTo(left.UsedAtUnixMs));
        while (_recent.Count > RecentLimit)
        {
            _recent.RemoveAt(_recent.Count - 1);
        }
    }

    private void SaveRecent()
    {
        try
        {
            using Godot.FileAccess? file = Godot.FileAccess.Open(RecentPath, Godot.FileAccess.ModeFlags.Write);
            if (file is null)
            {
                return;
            }

            foreach (RecentRoom room in _recent)
            {
                file.StoreString(room.EndPoint + "\t" + room.RoomName + "\t"
                    + room.UsedAtUnixMs.ToString(CultureInfo.InvariantCulture) + "\n");
            }
        }
        catch (Exception)
        {
            // 写失败静默：最近连接只是便利功能。
        }
    }

    private static string FormatEndPoint(IPEndPoint endPoint) =>
        endPoint.Address.ToString() + ":" + endPoint.Port.ToString(CultureInfo.InvariantCulture);

    /// <summary>把动作排到主线程；对象已释放时什么也不做。</summary>
    private void PostToMainThread(Action action)
    {
        try
        {
            Callable.From(action).CallDeferred();
        }
        catch (ObjectDisposedException)
        {
        }
    }

    /// <summary>
    /// 行身份键：房间 roomId 的 16 字节内容（两个小端 64 位半），不是端点。
    /// 主端点跨轮在网卡间变化时仍命中同一行，无需等 10 秒过期；没有 16 字节 roomId（手动或旧构造）时回退主端点端口与地址字节。
    /// </summary>
    private readonly struct RoomRowKey : IEquatable<RoomRowKey>
    {
        private const int RoomIdByteLength = 16;
        private const ulong FnvOffsetBasis = 14695981039346656037UL;
        private const ulong FnvPrime = 1099511628211UL;

        private readonly ulong _low;
        private readonly ulong _high;

        private RoomRowKey(ulong low, ulong high)
        {
            _low = low;
            _high = high;
        }

        internal static RoomRowKey From(RoomCandidate candidate)
        {
            ReadOnlySpan<byte> roomId = candidate.RoomId.Span;
            if (roomId.Length == RoomIdByteLength)
            {
                return new RoomRowKey(
                    BinaryPrimitives.ReadUInt64LittleEndian(roomId),
                    BinaryPrimitives.ReadUInt64LittleEndian(roomId[sizeof(ulong)..]));
            }

            return FromEndPoint(candidate.EndPoint);
        }

        private static RoomRowKey FromEndPoint(IPEndPoint endPoint)
        {
            Span<byte> address = stackalloc byte[16];
            int written = endPoint.Address.TryWriteBytes(address, out int count) ? count : 0;
            ulong high = FnvOffsetBasis;
            for (int index = 0; index < written; index++)
            {
                high ^= address[index];
                high *= FnvPrime;
            }

            return new RoomRowKey((ulong)endPoint.Port, high);
        }

        public bool Equals(RoomRowKey other) => _low == other._low && _high == other._high;

        public override bool Equals(object? obj) => obj is RoomRowKey other && Equals(other);

        public override int GetHashCode() => HashCode.Combine(_low, _high);
    }

    private sealed class RowEntry
    {
        internal RowEntry(RoomRow row, RoomCandidate candidate)
        {
            Row = row;
            Candidate = candidate;
        }

        internal RoomRow Row { get; }

        internal RoomCandidate Candidate { get; set; }
    }

    private readonly record struct RecentRoom(string EndPoint, string RoomName, long UsedAtUnixMs);
}
