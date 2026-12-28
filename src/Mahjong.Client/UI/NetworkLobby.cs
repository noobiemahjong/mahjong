using System.Net;
using Godot;
using Mahjong.Client.Audio;
using Mahjong.Client.Network;
using Mahjong.Client.Settings;
using Mahjong.Client.View;
using Mahjong.Core.Content;
using Mahjong.Core.Protocol;
using Mahjong.Core.Rules;
using Mahjong.Session;
using Mahjong.Session.Network;
using Mahjong.Session.Network.Discovery;
using Mahjong.Session.Settings;
using LobbyClient = Mahjong.Client.Network.NetworkLobby;

namespace Mahjong.Client.UI;

/// <summary>
/// 局域网大厅界面（T-2c §4 D5）：一个场景承载三态——<see cref="LanUiMode.Browse"/> 是房间列表
/// （<see cref="RoomList"/> 子实例 + 创建房间面板），<see cref="LanUiMode.Join"/>/<see cref="LanUiMode.Spectate"/>
/// 是直连加入的大厅面板。三态先按模式判定，再才看 <see cref="Startup.JoinOptions"/>，因此 Browse 在没有命令行参数时不会早退。
/// 加入只经 <see cref="LobbyClient.AttachRoomList"/> 订阅列表的 <c>JoinRequested</c>；观战行走观战角色（<see cref="HandshakeRoles.Spectator"/>）的同一加入路径。
/// 连接由 <see cref="LobbyClient"/> 发起；事件在网络线程触发，本类只经 <c>CallDeferred</c> 回主线程改节点。
/// 不读权威态；对局场景只按字符串切，不引用其脚本类型。
/// </summary>
public partial class NetworkLobby : Control
{
    /// <summary>主界面场景；点「返回」切回主界面。</summary>
    private const string StartupScenePath = "res://Startup.tscn";

    /// <summary>房主窗口场景；创建房间成功后切过去。</summary>
    private const string LanHostScenePath = "res://UI/LanHost.tscn";

    /// <summary>对局场景（由 U5 产出）；本类只按字符串切场景。</summary>
    private const string LanGameScenePath = "res://LanGame.tscn";

    /// <summary>创建面板的缺省房间名。</summary>
    private const string DefaultRoomName = "玩家 的房间";

    private LanUiMode _mode = LanUiMode.Browse;
    private LobbyClient? _lobby;
    private RoomList? _roomList;
    private byte _role = HandshakeRoles.Player;
    private byte _selfSeat = byte.MaxValue;
    private LobbyStatePayload? _lastLobbyState;
    private SeatProfileEntry[]? _lastSeatProfiles;
    private bool _joined;
    private bool _closed;
    private bool _matchTaken;

    private Label _title = null!;
    private Label _statusLine = null!;
    private Label _seatLine = null!;
    private Label _lobbyLine = null!;
    private Control _roomCodeBar = null!;
    private Label _roomCodeLabel = null!;
    private Button _copyRoomCodeButton = null!;
    private string _activeRoomCode = string.Empty;
    private Label _spectatorCountLabel = null!;
    private Button _readyButton = null!;
    private Button _startButton = null!;
    private Button _createRoomButton = null!;
    private Control _leftSpacer = null!;
    private Button _backButton = null!;
    private Button _headerRefreshButton = null!;
    private Control _browsePane = null!;
    private Control _lobbyPane = null!;
    private Control _createPanel = null!;
    private LineEdit _roomNameInput = null!;
    private LineEdit _roomPasswordInput = null!;
    private Button _createButton = null!;
    private Button _cancelButton = null!;
    private Label _createErrorLine = null!;
    private MatchRulesSelector _rulesSelector = null!;
    private string _roomRulesSummary = string.Empty;
    private ConnectingOverlay _connectingOverlay = null!;
    private readonly LobbySeatSlot[] _seatSlots = new LobbySeatSlot[4];

    /// <summary>装配节点、接信号，按 <see cref="Startup.LanUiMode"/> 进入对应态。</summary>
    public override void _Ready()
    {
        UiFont.Apply(this);

        _title = GetNode<Label>("%Title");
        _statusLine = GetNode<Label>("%StatusLine");
        _seatLine = GetNode<Label>("%SeatLine");
        _lobbyLine = GetNode<Label>("%LobbyLine");
        _roomCodeBar = GetNode<Control>("%RoomCodeBar");
        _roomCodeLabel = GetNode<Label>("%RoomCodeLabel");
        _copyRoomCodeButton = GetNode<Button>("%CopyRoomCodeButton");
        StyleFlatPillButton(_copyRoomCodeButton);
        _copyRoomCodeButton.Pressed += OnCopyRoomCodePressed;
        _spectatorCountLabel = GetNode<Label>("%SpectatorCountLabel");
        _readyButton = GetNode<Button>("%ReadyButton");
        _startButton = GetNode<Button>("%StartButton");
        _createRoomButton = GetNode<Button>("%CreateRoomButton");
        _leftSpacer = GetNode<Control>("%LeftSpacer");
        _backButton = GetNode<Button>("%BackButton");
        _headerRefreshButton = GetNode<Button>("%HeaderRefreshButton");
        _browsePane = GetNode<Control>("%BrowsePane");
        _lobbyPane = GetNode<Control>("%LobbyPane");
        _createPanel = GetNode<Control>("%CreatePanel");
        _roomNameInput = GetNode<LineEdit>("%RoomName");
        _roomPasswordInput = GetNode<LineEdit>("%RoomPassword");
        _createButton = GetNode<Button>("%CreateButton");
        _cancelButton = GetNode<Button>("%CancelButton");
        _createErrorLine = GetNode<Label>("%ErrorLine");
        _connectingOverlay = GetNode<ConnectingOverlay>("%ConnectingOverlay");
        _roomList = GetNodeOrNull<RoomList>("%RoomList");
        for (int index = 0; index < _seatSlots.Length; index++)
        {
            _seatSlots[index] = GetNode<LobbySeatSlot>($"%SeatSlot{index}");
        }

        _roomList?.SetEmbeddedMode(true);

        _title.Text = "局域网大厅";
        _readyButton.Text = "准备";
        _startButton.Text = "开始对局";
        _createRoomButton.Text = "创建房间";
        _createButton.Text = "创建";
        _cancelButton.Text = "取消";
        _seatLine.Text = "座位：—";
        _lobbyLine.Text = "大厅：—";
        _spectatorCountLabel.Text = "观战人数：—";
        _readyButton.Disabled = true;
        _startButton.Visible = false;
        _startButton.Disabled = true;
        _createPanel.Visible = false;
        _createErrorLine.Text = string.Empty;
        ClientSettingsData profile = ClientSettings.Current;
        _roomNameInput.Text = string.IsNullOrWhiteSpace(profile.PlayerName)
            ? DefaultRoomName
            : profile.PlayerName + " 的房间";
        _roomPasswordInput.Text = string.Empty;

        Control createCard = GetNode<Control>("CreatePanel/Center/Card");
        createCard.CustomMinimumSize = new Vector2(620, 0);
        VBoxContainer createForm = GetNode<VBoxContainer>("CreatePanel/Center/Card/ShellVBox/FormMargin/VBox");
        _rulesSelector = new MatchRulesSelector
        {
            Value = profile.ToMatchRules(),
        };
        createForm.AddChild(_rulesSelector);
        createForm.MoveChild(_rulesSelector, _createErrorLine.GetIndex());

        _createRoomButton.Pressed += OnCreateRoomPressed;
        _createButton.Pressed += OnCreatePressed;
        _cancelButton.Pressed += OnCancelPressed;
        _readyButton.Pressed += OnReadyPressed;
        _startButton.Pressed += OnStartPressed;
        _backButton.Pressed += OnBackPressed;
        _headerRefreshButton.Pressed += () => _roomList?.TriggerRefresh();

        AudioManager.Instance?.PlayBgm(BgmKind.MainMenu);
        RefreshSeatSlots();

        LobbyClient? returned = Startup.TakePendingReturnLobby();
        if (returned is not null && returned.Connection is { IsOpen: true })
        {
            _lobby = returned;
            _role = returned.Role;
            _selfSeat = returned.SelfSeat;
            _joined = true;
            returned.Joined += OnJoined;
            returned.Rejected += OnRejected;
            returned.Failed += OnFailed;
            returned.LobbyChanged += OnLobbyChanged;
            returned.SeatProfilesChanged += OnSeatProfilesChanged;
            returned.Closed += OnClosed;
            returned.SendReturnToLobby();

            HideBrowse();
            SetLobbyPanelVisible(true);
            _seatLine.Text = _selfSeat == byte.MaxValue ? "座位：观战（255）" : "座位：" + _selfSeat;
            _statusLine.Text = "已返回房间。";
            _spectatorCountLabel.Text = _selfSeat == byte.MaxValue ? "观战人数：≥ 1（当前为观战席）" : "观战人数：由房主同步";
            UpdateRoomCodeBar(Startup.PublicLobbyRoomCode ?? returned.Welcome?.RoomCode);
            _lastSeatProfiles = returned.SeatProfiles;
            if (returned.Lobby is { } returnedState)
            {
                OnLobbyChanged(returnedState);
            }
            else
            {
                _readyButton.Text = "准备";
                _readyButton.Disabled = _role != HandshakeRoles.Player || _selfSeat == byte.MaxValue;
                _startButton.Visible = false;
                _startButton.Disabled = true;
                RefreshSeatSlots();
            }

            return;
        }

        if (returned is not null)
        {
            _ = returned.DisposeAsync();
        }

        // 先判模式：Browse 没有 JoinOptions 也不早退；未知模式按房间列表处理。
        _mode = ResolveMode();
        try
        {
            switch (_mode)
            {
                case LanUiMode.Join:
                case LanUiMode.Spectate:
                    BeginDirectJoin();
                    break;
                default:
                    _mode = LanUiMode.Browse;
                    EnterBrowse();
                    break;
            }
        }
        catch (Exception exception)
        {
            // 内容目录等启动期失败没有可恢复路径：一行 stderr + 退 1（与单机场景同一口径）。
            GD.PrintErr("LAN LOBBY FAILED: " + exception.GetType().Name + ": " + exception.Message);
            GetTree().Quit(1);
        }
    }

    /// <summary>取连接与列表订阅；未移交对局时释放连接（已移交的连接归 <c>LanMatch</c>）。</summary>
    public override void _ExitTree()
    {
        RoomList? roomList = _roomList;
        _roomList = null;
        if (roomList is not null)
        {
            roomList.JoinSpectateRequested -= OnSpectateRequested;
        }

        LobbyClient? lobby = _lobby;
        _lobby = null;
        if (lobby is not null)
        {
            _ = lobby.DisposeAsync();
        }
    }

    /// <summary>模式判定：命令行给的模式优先，其次是 <see cref="Startup.JoinOptions"/> 的角色，都没有就是 Browse。</summary>
    /// <returns>本次界面的三态之一。</returns>
    private static LanUiMode ResolveMode()
    {
        if (Startup.LanUiMode != LanUiMode.None)
        {
            return Startup.LanUiMode;
        }

        return Startup.JoinOptions switch
        {
            { IsSpectator: true } => LanUiMode.Spectate,
            not null => LanUiMode.Join,
            _ => LanUiMode.Browse,
        };
    }

    /// <summary>Browse：房间列表挂到大厅上（只经 <c>AttachRoomList</c> 订阅加入），并显示创建入口。</summary>
    private void EnterBrowse()
    {
        _role = HandshakeRoles.Player;
        _lobby = CreateLobby(_role);
        _lobby.AttachRoomList(_roomList);

        if (_roomList is not null)
        {
            _roomList.JoinSpectateRequested += OnSpectateRequested;
            _roomList.Visible = true;
        }

        _createRoomButton.Visible = true;
        SetLobbyPanelVisible(false);
    }

    /// <summary>直连加入/观战（<c>--join</c>/<c>--spectate</c>）：列表整体移除，直接进大厅面板。</summary>
    private void BeginDirectJoin()
    {
        _role = _mode == LanUiMode.Spectate ? HandshakeRoles.Spectator : HandshakeRoles.Player;
        _createRoomButton.Visible = false;
        SetLobbyPanelVisible(true);

        RoomList? roomList = _roomList;
        _roomList = null;
        if (roomList is not null)
        {
            roomList.Visible = false;
            roomList.QueueFree();
        }

        LanJoinOptions? options = Startup.JoinOptions;
        if (options is null)
        {
            _statusLine.Text = "缺少 --join/--spectate 参数。";
            _readyButton.Disabled = true;
            _startButton.Disabled = true;
            return;
        }

        _lobby = CreateLobby(_role);
        string connectingMessage = options.IsSpectator ? "正在以观战身份连接…" : "正在连接…";
        _statusLine.Text = connectingMessage;
        _connectingOverlay.ShowConnecting(connectingMessage);
        _ = JoinAsync(options);
    }

    /// <summary>建大厅实例并接全部事件；<see cref="Startup.Content"/> 随实例走，移交对局时用同一份。</summary>
    /// <param name="role">玩家或观战角色（<see cref="HandshakeRoles.Player"/>/<see cref="HandshakeRoles.Spectator"/>）。</param>
    /// <returns>已接好事件的大厅实例。</returns>
    private LobbyClient CreateLobby(byte role)
    {
        var lobby = new LobbyClient(role, Startup.Content);
        lobby.Joined += OnJoined;
        lobby.Rejected += OnRejected;
        lobby.Failed += OnFailed;
        lobby.LobbyChanged += OnLobbyChanged;
        lobby.SeatProfilesChanged += OnSeatProfilesChanged;
        lobby.Closed += OnClosed;
        return lobby;
    }

    /// <summary>
    /// 换角色（Browse 里点「观战」）：停旧实例的订阅与列表挂载，再按新角色重建；
    /// 新大厅必须重新接上列表（<see cref="LobbyClient.AttachRoomList"/>），否则 Browse 的行「加入 / 观战」
    /// 没有订阅者接收，<see cref="RoomList"/> 会永远停在「连接中…」。
    /// </summary>
    /// <param name="role">新的玩家或观战角色。</param>
    private void SwitchRole(byte role)
    {
        _role = role;
        LobbyClient? previous = _lobby;
        _lobby = null;
        if (previous is not null)
        {
            previous.Joined -= OnJoined;
            previous.Rejected -= OnRejected;
            previous.Failed -= OnFailed;
            previous.LobbyChanged -= OnLobbyChanged;
            previous.SeatProfilesChanged -= OnSeatProfilesChanged;
            previous.Closed -= OnClosed;
            previous.AttachRoomList(null);
            _ = previous.DisposeAsync();
        }

        // 摘除订阅后没有人回写连接结果：先复位「连接中」，再按 Browse 语义重挂到新大厅。
        _roomList?.ResetConnection();
        _lobby = CreateLobby(role);
        _lobby.AttachRoomList(_roomList);
    }

    /// <summary>直连加入：三态结果由事件驱动界面，异常只写状态行。</summary>
    /// <param name="options">目标地址、端口与角色。</param>
    private async Task JoinAsync(LanJoinOptions options)
    {
        LobbyClient? lobby = _lobby;
        if (lobby is null)
        {
            return;
        }

        try
        {
            await lobby.JoinAsync(options, string.Empty, CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception exception)
        {
            PostToMainThread(() => _statusLine.Text = "加入失败：" + exception.Message);
        }
    }

    /// <summary>观战加入：观战角色的同一路径，结果回写列表的错误行；成功后由 <c>Joined</c> 切换既定界面。</summary>
    /// <param name="candidate">列表行对应的候选。</param>
    /// <param name="password">密码输入框内容。</param>
    private async Task JoinSpectateAsync(RoomCandidate candidate, string password)
    {
        LobbyClient? lobby = _lobby;
        if (lobby is null)
        {
            return;
        }

        RoomJoinResult result;
        try
        {
            result = await lobby
                .JoinCandidateAsync(candidate, password, CancellationToken.None)
                .ConfigureAwait(false);
        }
        catch (Exception exception)
        {
            string message = "观战连接失败：" + exception.Message;
            PostToMainThread(() => FailSpectate(message));
            return;
        }

        if (result.Status != RoomJoinStatus.Joined)
        {
            string reason = Describe(result);
            PostToMainThread(() => FailSpectate(reason));
        }
    }

    /// <summary>观战失败回到 Browse：换回玩家角色（列表重挂到新大厅），再把原因写回列表错误行。</summary>
    /// <param name="reason">失败原因；空时列表用自己的兜底文案。</param>
    private void FailSpectate(string reason)
    {
        if (_mode == LanUiMode.Browse && !_joined)
        {
            SwitchRole(HandshakeRoles.Player);
        }

        _roomList?.OnConnectResult(false, reason);
    }

    /// <summary>收到 Welcome：隐藏列表、显示大厅面板，座位与 Ready/Start 可用性按角色与座位定。</summary>
    /// <param name="welcome">握手结果。</param>
    private void OnJoined(WelcomeMessage welcome)
    {
        _joined = true;
        _selfSeat = welcome.SelfSeat;
        PostToMainThread(() =>
        {
            _connectingOverlay.HideConnecting();
            // 观战成功时列表由订阅方直接发起了加入，连接结果的按钮状态在这里补回。
            _roomList?.OnConnectResult(true, null);
            HideBrowse();
            SetLobbyPanelVisible(true);
            _seatLine.Text = welcome.SelfSeat == byte.MaxValue
                ? "座位：观战（255）"
                : "座位：" + welcome.SelfSeat;
            MatchRules roomRules = MatchRulesCodec.ParseOrDefault(welcome.Settings, Startup.Content);
            _roomRulesSummary = roomRules.FormatSummary();
            string baseStatus = welcome.SelfSeat == byte.MaxValue ? "已加入（观战）。" : "已加入。";
            _statusLine.Text = baseStatus + "   玩法：" + _roomRulesSummary;
            UpdateRoomCodeBar(Startup.PublicLobbyRoomCode ?? welcome.RoomCode);
            _spectatorCountLabel.Text = welcome.SelfSeat == byte.MaxValue ? "观战人数：≥ 1（当前为观战席）" : "观战人数：由房主同步";
            _readyButton.Text = "准备";
            _readyButton.Visible = false;
            _readyButton.Disabled = true;
            _startButton.Visible = false;
            _startButton.Disabled = true;
            RefreshSeatSlots();
        });
    }

    private void OnRejected(byte reason) =>
        PostToMainThread(() =>
        {
            _connectingOverlay.HideConnecting();
            _statusLine.Text = RejectReasonTexts.Describe(reason);
        });

    private void OnFailed(string reason) =>
        PostToMainThread(() =>
        {
            _connectingOverlay.HideConnecting();
            _statusLine.Text = "连接失败：" + reason;
        });

    /// <summary>
    /// 大厅态：写五字段；观战只旁看（Ready/Start 恒禁用）；对局中且本连接不是观战 → 移交连接并切牌桌。
    /// </summary>
    /// <param name="payload">五字段大厅态。</param>
    private void OnLobbyChanged(LobbyStatePayload payload) =>
        PostToMainThread(() =>
        {
            _lastLobbyState = payload;
            string state = payload.State switch
            {
                LobbyStates.Waiting => "等待中",
                LobbyStates.Playing => "对局中",
                _ => "已关闭",
            };
            _lobbyLine.Text = "大厅：" + state
                + "   人数：" + payload.Players + "/" + payload.MaxPlayers
                + "   准备位：" + payload.ReadyMask
                + "   房主：" + (payload.HostSeat == LobbyStatePayload.NoHost
                    ? "无"
                    : payload.HostSeat.ToString());
            RefreshSeatSlots();

            if (_role != HandshakeRoles.Player)
            {
                _readyButton.Visible = false;
                _readyButton.Disabled = true;
                _startButton.Visible = false;
                _startButton.Disabled = true;
            }
            else
            {
                bool isHost = _selfSeat < LobbyStatePayload.SeatCount
                    && payload.HostSeat == _selfSeat;
                _readyButton.Text = IsSelfReady ? "取消准备" : "准备";
                _readyButton.Visible = !isHost;
                _readyButton.Disabled = isHost
                    || _closed
                    || payload.State != LobbyStates.Waiting;
                _startButton.Visible = isHost;
                _startButton.Disabled = !isHost
                    || _closed
                    || payload.State != LobbyStates.Waiting
                    || payload.Players < 1
                    || !AreAllNonHostPlayersReady(payload);
            }

            if (payload.State == LobbyStates.Playing
                && !_matchTaken
                && _lobby is not null)
            {
                TakeMatch();
            }
        });

    private bool AreAllNonHostPlayersReady(LobbyStatePayload payload)
    {
        for (int seat = 0; seat < LobbyStatePayload.SeatCount; seat++)
        {
            if (seat == payload.HostSeat)
            {
                continue;
            }

            bool isHumanOccupied = _lastSeatProfiles is { Length: 4 }
                ? _lastSeatProfiles[seat] is { Occupied: true, IsBot: false }
                : seat < payload.Players;
            if (isHumanOccupied && ((payload.ReadyMask & (1 << seat)) == 0 || (payload.SettlingMask & (1 << seat)) != 0))
            {
                return false;
            }
        }

        return true;
    }

    private void OnSeatProfilesChanged(SeatProfileEntry[] profiles) =>
        PostToMainThread(() =>
        {
            _lastSeatProfiles = profiles;
            RefreshSeatSlots();
            if (_lastLobbyState is { } latest && _role == HandshakeRoles.Player)
            {
                bool isHost = _selfSeat < LobbyStatePayload.SeatCount
                    && latest.HostSeat == _selfSeat;
                _readyButton.Visible = !isHost;
                _readyButton.Disabled = isHost
                    || _closed
                    || latest.State != LobbyStates.Waiting;
                _startButton.Visible = isHost;
                _startButton.Disabled = !isHost
                    || _closed
                    || latest.State != LobbyStates.Waiting
                    || latest.Players < 1
                    || !AreAllNonHostPlayersReady(latest);
            }
        });

    private void OnClosed() =>
        PostToMainThread(() =>
        {
            _connectingOverlay.HideConnecting();
            _closed = true;
            _readyButton.Disabled = true;
            _startButton.Disabled = true;
            if (_joined && !_matchTaken)
            {
                _statusLine.Text = "连接已断开。";
            }
        });

    /// <summary>本座当前是否处于已准备状态。</summary>
    private bool IsSelfReady =>
        _selfSeat < LobbyStatePayload.SeatCount
        && _lastLobbyState is { } state
        && (state.ReadyMask & (1 << _selfSeat)) != 0;

    /// <summary>Ready（verb 7）：直写帧、不经 <c>InputRouter</c>，按当前状态切换准备/取消准备。</summary>
    private void OnReadyPressed()
    {
        AudioManager.Instance?.PlaySfx(SfxKind.Button);
        _lobby?.SendReady(!IsSelfReady);
    }

    /// <summary>Start（verb 6）：只对房主座有效，非房主发送被服务端忽略。</summary>
    private void OnStartPressed()
    {
        AudioManager.Instance?.PlaySfx(SfxKind.Button);
        _lobby?.SendStart();
    }

    private static void StyleFlatPillButton(Button button)
    {
        static StyleBoxFlat Make(Color bg, Color border)
        {
            var box = new StyleBoxFlat
            {
                BgColor = bg,
                BorderColor = border,
                ContentMarginLeft = 14,
                ContentMarginRight = 14,
                ContentMarginTop = 5,
                ContentMarginBottom = 5,
                CornerDetail = 8,
            };
            box.SetBorderWidthAll(1);
            box.SetCornerRadiusAll(8);
            return box;
        }

        button.AddThemeStyleboxOverride("normal", Make(new Color(0.106f, 0.478f, 0.345f, 1f), new Color(0.067f, 0.420f, 0.294f, 1f)));
        button.AddThemeStyleboxOverride("hover", Make(new Color(0.145f, 0.569f, 0.416f, 1f), new Color(0.400f, 0.890f, 0.933f, 0.95f)));
        button.AddThemeStyleboxOverride("pressed", Make(new Color(0.078f, 0.380f, 0.275f, 1f), new Color(0.067f, 0.420f, 0.294f, 1f)));
        button.AddThemeStyleboxOverride("focus", new StyleBoxEmpty());
        button.AddThemeColorOverride("font_color", Colors.White);
        button.AddThemeColorOverride("font_hover_color", Colors.White);
        button.AddThemeColorOverride("font_pressed_color", Colors.White);
    }

    private void UpdateRoomCodeBar(string? roomCode)
    {
        string code = RoomCodeGenerator.Normalize(roomCode);
        _activeRoomCode = code;
        _roomCodeBar.Visible = !string.IsNullOrEmpty(code);
        _roomCodeLabel.Text = string.IsNullOrEmpty(code) ? "房间码：—" : $"房间码：{code}";
        _copyRoomCodeButton.Text = "复制房间码";
    }

    private void OnCopyRoomCodePressed()
    {
        if (string.IsNullOrEmpty(_activeRoomCode))
        {
            return;
        }

        AudioManager.Instance?.PlaySfx(SfxKind.Button);
        DisplayServer.ClipboardSet(_activeRoomCode);
        _copyRoomCodeButton.Text = "已复制";
    }

    private void OnBackPressed()
    {
        AudioManager.Instance?.PlaySfx(SfxKind.Button);
        string target = Startup.ReturnToPublicRoom ? Startup.PublicRoomScenePath : StartupScenePath;
        Error sceneError = GetTree().ChangeSceneToFile(target);
        if (sceneError != Error.Ok)
        {
            ReportSceneSwitchFailure(sceneError, _statusLine, target);
        }
    }

    /// <summary>Browse 的行「观战」：换成 role 1 的大厅再走同一加入路径。</summary>
    /// <param name="candidate">被点的候选。</param>
    /// <param name="password">密码输入框内容。</param>
    private void OnSpectateRequested(RoomCandidate candidate, string password)
    {
        if (_mode != LanUiMode.Browse || _joined)
        {
            return;
        }

        SwitchRole(HandshakeRoles.Spectator);
        _ = JoinSpectateAsync(candidate, password);
    }

    private void OnCreateRoomPressed()
    {
        AudioManager.Instance?.PlaySfx(SfxKind.Button);
        _roomPasswordInput.Text = string.Empty;
        _createErrorLine.Text = string.Empty;
        _rulesSelector.Value = ClientSettings.Current.ToMatchRules();
        _createPanel.Visible = true;
    }

    private void OnCancelPressed()
    {
        AudioManager.Instance?.PlaySfx(SfxKind.Button);
        _createPanel.Visible = false;
    }

    /// <summary>
    /// 创建房间：校验端口与房间码后在**同进程**起宿主（发现应答延后到房主客户端 Joined），
    /// 成功则把参数写回 <see cref="Startup"/> 并切房主窗口；失败只写面板错误行、留在列表（不退出进程）。
    /// 起好宿主却切不过去时先回滚宿主再留列表，否则端口一直被占，再点「创建」只会永远失败。
    /// </summary>
    private void OnCreatePressed()
    {
        string roomName = _roomNameInput.Text.Trim();
        if (roomName.Length == 0)
        {
            roomName = DefaultRoomName;
        }

        string password = _roomPasswordInput.Text.Trim();
        MatchRules selectedRules = _rulesSelector.Value;
        ClientSettings.Update(current => current.WithMatchRules(selectedRules));
        ClientSettingsData settings = ClientSettings.Current;

        try
        {
            var options = new LanHostOptions(
                LanHostOptions.SingleRoomCode,
                settings.LanDiscoveryPort,
                settings.LanGamePort,
                roomName,
                password,
                selectedRules);
            LanHostMode mode = LanHostMode.Start(options, Startup.Content, deferAdvertising: true);
            Startup.SetHost(options, mode);
        }
        catch (Exception exception)
        {
            _createErrorLine.Text = "创建房间失败：" + exception.Message;
            return;
        }

        _createPanel.Visible = false;
        Error sceneError = GetTree().ChangeSceneToFile(LanHostScenePath);
        if (sceneError != Error.Ok)
        {
            RollBackStartedHost();
            _createPanel.Visible = true;
            ReportSceneSwitchFailure(sceneError, _createErrorLine, LanHostScenePath);
        }
    }

    /// <summary>
    /// 切房主场景失败的回滚：按 <see cref="LanHostMode.DisposeAsync"/> 停掉刚起的宿主（TCP/UDP 端口随之让出），
    /// 并清掉 <see cref="Startup.HostMode"/>/<see cref="Startup.HostOptions"/> 句柄；界面留在列表。
    /// 释放不等待（与本类 <c>_ExitTree</c>、<c>SwitchRole</c> 同一口径）。
    /// </summary>
    private static void RollBackStartedHost()
    {
        LanHostMode? mode = Startup.HostMode;
        Startup.ClearHost();
        if (mode is not null)
        {
            _ = mode.DisposeAsync();
        }
    }

    /// <summary>把连接移交给对局并切场景；成功移交后本场景不再持有大厅，<see cref="_ExitTree"/> 因此不释放连接。</summary>
    private void TakeMatch()
    {
        if (_lobby is not { } lobby)
        {
            return;
        }

        _matchTaken = true;
        try
        {
            LanMatch.Take(lobby);
        }
        catch (Exception exception)
        {
            _matchTaken = false;
            _statusLine.Text = "移交对局失败：" + exception.Message;
            return;
        }

        _lobby = null;
        Error sceneError = GetTree().ChangeSceneToFile(LanGameScenePath);
        if (sceneError != Error.Ok)
        {
            ReportSceneSwitchFailure(sceneError, _statusLine, LanGameScenePath);
        }
    }

    /// <summary>切场景失败不静默：一行 stderr + 界面上的目标场景与 Godot 错误名；进程继续，界面留在原地。</summary>
    /// <param name="error">ChangeSceneToFile 的返回值。</param>
    /// <param name="target">承接错误文案的标签。</param>
    /// <param name="scenePath">切换失败的场景路径。</param>
    private static void ReportSceneSwitchFailure(Error error, Label target, string scenePath)
    {
        string message = "切换场景失败：" + scenePath + "（" + error.ToString() + "）";
        GD.PrintErr("LAN LOBBY FAILED: " + message);
        target.Text = message;
    }

    private void HideBrowse()
    {
        RoomList? roomList = _roomList;
        if (roomList is not null)
        {
            roomList.JoinSpectateRequested -= OnSpectateRequested;
            roomList.Visible = false;
            _roomList = null;
        }

        _browsePane.Visible = false;
        _createRoomButton.Visible = false;
        _createPanel.Visible = false;
    }

    /// <summary>大厅面板与 Browse 列表互斥显隐；Browse 期只显示房间列表与创建入口。</summary>
    /// <param name="visible">是否显示大厅等待态。</param>
    private void SetLobbyPanelVisible(bool visible)
    {
        _lobbyPane.Visible = visible;
        _browsePane.Visible = !visible;
        _headerRefreshButton.Visible = !visible;
        _leftSpacer.CustomMinimumSize = new Vector2(visible ? 44 : 100, 0);
        _title.Text = visible ? "局域网大厅" : "局域网房间列表";
    }

    /// <summary>根据最新大厅态与本机档案刷新四座槽位卡片。</summary>
    private void RefreshSeatSlots()
    {
        ClientSettingsData profile = ClientSettings.Current;
        int players = _lastLobbyState?.Players ?? (_selfSeat < 4 ? 1 : 0);
        byte readyMask = _lastLobbyState?.ReadyMask ?? 0;
        byte settlingMask = _lastLobbyState?.SettlingMask ?? 0;
        byte hostSeat = _lastLobbyState?.HostSeat ?? LobbyStatePayload.NoHost;

        for (int seat = 0; seat < _seatSlots.Length; seat++)
        {
            bool isSelf = _selfSeat == seat;
            bool isHost = hostSeat == seat;
            bool isReady = (readyMask & (1 << seat)) != 0;
            bool isSettling = (settlingMask & (1 << seat)) != 0;
            SeatProfileEntry? remote = _lastSeatProfiles is { Length: 4 } ? _lastSeatProfiles[seat] : null;
            bool isHumanOccupied = remote is { Occupied: true, IsBot: false };
            bool occupied = isSelf || isHost || isReady || isHumanOccupied || seat < players;
            string name = isSelf
                ? profile.PlayerName
                : (isHumanOccupied && !string.IsNullOrWhiteSpace(remote!.Value.Name)
                    ? remote.Value.Name
                    : (isHost ? "房主" : $"玩家 {seat + 1}"));
            ushort avatarId = isSelf
                ? profile.AvatarId
                : (isHumanOccupied && remote!.Value.AvatarId is >= 1 and <= 18
                    ? remote.Value.AvatarId
                    : (ushort)((seat % 4) + 1));
            _seatSlots[seat].UpdateSlot(seat, occupied, name, avatarId, isHost, isReady, isSelf, isSettling);
        }
    }

    /// <summary>三态结果的中文文案，只上界面不上线。</summary>
    /// <param name="result">加入三态结果。</param>
    /// <returns>失败原因文案。</returns>
    private static string Describe(RoomJoinResult result) => result.Status switch
    {
        RoomJoinStatus.Rejected => RejectReasonTexts.Describe(result.RejectReason),
        RoomJoinStatus.Failed => string.IsNullOrWhiteSpace(result.FailureReason)
            ? "连接失败"
            : "连接失败：" + result.FailureReason,
        _ => "已加入房间",
    };

    /// <summary>把动作排到主线程；节点已释放时什么也不做。</summary>
    /// <param name="action">要执行的界面动作。</param>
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
