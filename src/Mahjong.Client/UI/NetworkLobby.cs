using Godot;
using Mahjong.Client.Network;
using Mahjong.Client.View;
using Mahjong.Core.Protocol;
using LobbyClient = Mahjong.Client.Network.NetworkLobby;

namespace Mahjong.Client.UI;

/// <summary>
/// 加入/观战占位界面（T-2 §7）：只放状态文本与 Ready/Start 两个按钮，中文经 <see cref="UiFont.Apply"/>。
/// 连接由 <see cref="LobbyClient"/> 发起；事件在网络线程触发，本类只经 <c>CallDeferred</c> 回主线程改文本。
/// </summary>
public partial class NetworkLobby : Control
{
    private LobbyClient? _lobby;
    private byte _role = HandshakeRoles.Player;
    private bool _joined;
    private bool _closed;

    private Label _title = null!;
    private Label _statusLine = null!;
    private Label _seatLine = null!;
    private Label _lobbyLine = null!;
    private Button _readyButton = null!;
    private Button _startButton = null!;

    /// <summary>装配节点、接信号，并按 <see cref="Startup.JoinOptions"/> 发起一次加入。</summary>
    public override void _Ready()
    {
        UiFont.Apply(this);

        _title = GetNode<Label>("Title");
        _statusLine = GetNode<Label>("StatusLine");
        _seatLine = GetNode<Label>("SeatLine");
        _lobbyLine = GetNode<Label>("LobbyLine");
        _readyButton = GetNode<Button>("ReadyButton");
        _startButton = GetNode<Button>("StartButton");

        _title.Text = "局域网大厅";
        _readyButton.Text = "准备";
        _startButton.Text = "开始对局";
        _seatLine.Text = "座位：—";
        _lobbyLine.Text = "大厅：—";
        _readyButton.Disabled = true;
        _startButton.Disabled = true;

        LanJoinOptions? options = Startup.JoinOptions;
        if (options is null)
        {
            _statusLine.Text = "缺少 --join/--spectate 参数。";
            return;
        }

        _role = options.Role;
        _lobby = new LobbyClient(options.Role);
        _lobby.Joined += OnJoined;
        _lobby.Rejected += OnRejected;
        _lobby.Failed += OnFailed;
        _lobby.LobbyChanged += OnLobbyChanged;
        _lobby.Closed += OnClosed;
        _readyButton.Pressed += OnReadyPressed;
        _startButton.Pressed += OnStartPressed;

        _statusLine.Text = options.IsSpectator ? "正在以观战身份连接…" : "正在连接…";
        _ = JoinAsync(options);
    }

    /// <summary>释放连接与读循环。</summary>
    public override void _ExitTree()
    {
        LobbyClient? lobby = _lobby;
        _lobby = null;
        if (lobby is not null)
        {
            _ = lobby.DisposeAsync();
        }
    }

    private async Task JoinAsync(LanJoinOptions options)
    {
        LobbyClient? lobby = _lobby;
        if (lobby is null)
        {
            return;
        }

        try
        {
            await lobby.JoinAsync(options, string.Empty, CancellationToken.None);
        }
        catch (Exception exception)
        {
            PostToMainThread(() => _statusLine.Text = "加入失败：" + exception.Message);
        }
    }

    /// <summary>收到 Welcome：显示座位并解锁 Ready；观战只能在旁看，不送 Ready/Start。</summary>
    private void OnJoined(WelcomeMessage welcome)
    {
        _joined = true;
        PostToMainThread(() =>
        {
            _seatLine.Text = welcome.SelfSeat == byte.MaxValue
                ? "座位：观战（255）"
                : "座位：" + welcome.SelfSeat;
            _statusLine.Text = welcome.SelfSeat == byte.MaxValue ? "已加入（观战）。" : "已加入。";
            _readyButton.Disabled = welcome.SelfSeat == byte.MaxValue;
            _startButton.Disabled = welcome.SelfSeat == byte.MaxValue || _role != HandshakeRoles.Player;
        });
    }

    private void OnRejected(byte reason) =>
        PostToMainThread(() => _statusLine.Text = "连接被拒绝（原因 " + reason + "）。");

    private void OnFailed(string reason) =>
        PostToMainThread(() => _statusLine.Text = "连接失败：" + reason);

    private void OnLobbyChanged(Mahjong.Session.Network.LobbyStatePayload payload) =>
        PostToMainThread(() =>
        {
            string state = payload.State switch
            {
                Mahjong.Session.Network.LobbyStates.Waiting => "等待中",
                Mahjong.Session.Network.LobbyStates.Playing => "对局中",
                _ => "已关闭",
            };
            _lobbyLine.Text = "大厅：" + state
                + "   人数：" + payload.Players + "/" + payload.MaxPlayers
                + "   准备位：" + payload.ReadyMask
                + "   房主：" + (payload.HostSeat == Mahjong.Session.Network.LobbyStatePayload.NoHost
                    ? "无"
                    : payload.HostSeat.ToString());
            // 观战只旁看：Ready/Start 恒禁用，宿主广播 Sync kind 4 不得把按钮重新点亮（OnJoined 的禁用只是初值）。
            if (_role != HandshakeRoles.Player)
            {
                _readyButton.Disabled = true;
                _startButton.Disabled = true;
                return;
            }

            _readyButton.Disabled = _closed
                || payload.State != Mahjong.Session.Network.LobbyStates.Waiting;
        });

    private void OnClosed() =>
        PostToMainThread(() =>
        {
            _closed = true;
            _readyButton.Disabled = true;
            _startButton.Disabled = true;
            if (_joined)
            {
                _statusLine.Text = "连接已断开。";
            }
        });

    /// <summary>Ready（verb 7）：直写帧、不经 <c>InputRouter</c>，重复发送幂等。</summary>
    private void OnReadyPressed() => _lobby?.SendReady();

    /// <summary>Start（verb 6）：只对房主座有效，非房主发送被服务端忽略。</summary>
    private void OnStartPressed() => _lobby?.SendStart();

    /// <summary>把动作排到主线程；节点已释放时什么也不做。</summary>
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
}