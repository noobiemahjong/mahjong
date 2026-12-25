using System.Net;
using Godot;
using Mahjong.Client.Audio;
using Mahjong.Client.Network;
using Mahjong.Client.Settings;
using Mahjong.Client.View;
using Mahjong.Core.Content;
using Mahjong.Core.Protocol;
using Mahjong.Core.Rules;
using Mahjong.Session.Network;
using Mahjong.Session.Network.Discovery;
using Mahjong.Session.Settings;
using LobbyClient = Mahjong.Client.Network.NetworkLobby;

namespace Mahjong.Client.UI;

/// <summary>
/// 独立「互联网联机」页面：双 Tab「公网房间 / 服务器回放」。
/// 建房/加入/观战通过 HTTP 预检后直接复用 <see cref="LobbyClient"/> + <c>UI/NetworkLobby.tscn</c> + <c>LanGame.tscn</c>；
/// 回放 Tab 走一次性 token 下载到 <c>user://replays/</c> 后切入现有 <c>ReplayPlayer.tscn</c>。
/// </summary>
public partial class PublicRoom : Control
{
    private const string StartupScenePath = "res://Startup.tscn";
    private const string NetworkLobbyScenePath = "res://UI/NetworkLobby.tscn";

    private static readonly Color ActiveTabBg = new(0.106f, 0.478f, 0.345f, 1f);
    private static readonly Color InactiveTabBg = new(0.937f, 0.969f, 0.953f, 1f);
    private static readonly Color ActiveTabText = Colors.White;
    private static readonly Color InactiveTabText = new(0.208f, 0.388f, 0.322f, 1f);
    private static readonly Color OkColor = new(0.067f, 0.420f, 0.294f, 1f);
    private static readonly Color ErrColor = new(0.78f, 0.24f, 0.20f, 1f);

    private readonly CancellationTokenSource _lifetimeCts = new();
    private string _serverUrl = string.Empty;
    private bool _onReplaysTab;
    private bool _busy;

    private Button _roomsTabButton = null!;
    private Button _replaysTabButton = null!;
    private Label _serverUrlLabel = null!;
    private Label _statusLine = null!;
    private Control _roomsPane = null!;
    private Control _replaysPane = null!;
    private VBoxContainer _roomsListVBox = null!;
    private VBoxContainer _replaysListVBox = null!;
    private LineEdit _codeInput = null!;
    private LineEdit _passwordInput = null!;
    private LineEdit _replayFilterInput = null!;
    private Control _createPanel = null!;
    private LineEdit _createNameInput = null!;
    private LineEdit _createPasswordInput = null!;
    private Label _createErrorLine = null!;
    private MatchRulesSelector _rulesSelector = null!;
    private ConnectingOverlay _connectingOverlay = null!;

    public override void _Ready()
    {
        UiFont.Apply(this);

        _roomsTabButton = GetNode<Button>("%RoomsTabButton");
        _replaysTabButton = GetNode<Button>("%ReplaysTabButton");
        _serverUrlLabel = GetNode<Label>("%ServerUrlLabel");
        _statusLine = GetNode<Label>("%StatusLine");
        _roomsPane = GetNode<Control>("%RoomsPane");
        _replaysPane = GetNode<Control>("%ReplaysPane");
        _roomsListVBox = GetNode<VBoxContainer>("%RoomsListVBox");
        _replaysListVBox = GetNode<VBoxContainer>("%ReplaysListVBox");
        _codeInput = GetNode<LineEdit>("%CodeInput");
        _passwordInput = GetNode<LineEdit>("%PasswordInput");
        _replayFilterInput = GetNode<LineEdit>("%ReplayFilterInput");
        _createPanel = GetNode<Control>("%CreatePanel");
        _createNameInput = GetNode<LineEdit>("%CreateNameInput");
        _createPasswordInput = GetNode<LineEdit>("%CreatePasswordInput");
        _createErrorLine = GetNode<Label>("%CreateErrorLine");
        _connectingOverlay = GetNode<ConnectingOverlay>("%ConnectingOverlay");

        ClientSettingsData profile = ClientSettings.Current;
        _serverUrl = profile.PublicServerUrl;
        _serverUrlLabel.Text = string.IsNullOrEmpty(_serverUrl) ? "服务器：未配置" : $"服务器：{_serverUrl}";
        _createNameInput.Text = string.IsNullOrWhiteSpace(profile.PlayerName) ? "玩家 的房间" : profile.PlayerName + " 的房间";

        VBoxContainer createForm = GetNode<VBoxContainer>("%CreateForm");
        _rulesSelector = new MatchRulesSelector { Value = profile.ToMatchRules() };
        createForm.AddChild(_rulesSelector);
        createForm.MoveChild(_rulesSelector, _createErrorLine.GetIndex());

        _roomsTabButton.Pressed += () => SwitchTab(replays: false);
        _replaysTabButton.Pressed += () => SwitchTab(replays: true);
        GetNode<Button>("%RefreshButton").Pressed += OnRefreshPressed;
        GetNode<Button>("%BackButton").Pressed += OnBackPressed;
        GetNode<Button>("%JoinCodeButton").Pressed += () => BeginJoinByCode(_codeInput.Text, _passwordInput.Text, HandshakeRoles.Player);
        GetNode<Button>("%SpectateCodeButton").Pressed += () => BeginJoinByCode(_codeInput.Text, _passwordInput.Text, HandshakeRoles.Spectator);
        GetNode<Button>("%CreateRoomButton").Pressed += OnOpenCreatePanel;
        GetNode<Button>("%CreateConfirmButton").Pressed += OnConfirmCreateRoom;
        GetNode<Button>("%CreateCancelButton").Pressed += () => _createPanel.Visible = false;
        GetNode<Button>("%ReplaySearchButton").Pressed += () => _ = RefreshReplaysAsync();

        AudioManager.Instance?.PlayBgm(BgmKind.MainMenu);
        SwitchTab(replays: false);
    }

    public override void _ExitTree()
    {
        _lifetimeCts.Cancel();
        _lifetimeCts.Dispose();
    }

    private void SwitchTab(bool replays)
    {
        _onReplaysTab = replays;
        _roomsPane.Visible = !replays;
        _replaysPane.Visible = replays;
        StyleTab(_roomsTabButton, !replays);
        StyleTab(_replaysTabButton, replays);
        SetStatus(string.Empty, OkColor);

        if (replays)
        {
            _ = RefreshReplaysAsync();
        }
        else
        {
            _ = RefreshRoomsAsync();
        }
    }

    private void OnRefreshPressed()
    {
        AudioManager.Instance?.PlaySfx(SfxKind.Button);
        if (_onReplaysTab)
        {
            _ = RefreshReplaysAsync();
        }
        else
        {
            _ = RefreshRoomsAsync();
        }
    }

    private void OnBackPressed()
    {
        AudioManager.Instance?.PlaySfx(SfxKind.Button);
        Startup.ReturnToPublicRoom = false;
        Startup.PublicLobbyRoomCode = null;
        GetTree().ChangeSceneToFile(StartupScenePath);
    }

    private void OnOpenCreatePanel()
    {
        AudioManager.Instance?.PlaySfx(SfxKind.Button);
        _createErrorLine.Text = string.Empty;
        _createPanel.Visible = true;
    }

    private async Task RefreshRoomsAsync()
    {
        if (string.IsNullOrEmpty(_serverUrl))
        {
            SetStatus("未配置公网服务器，请返回主界面在设置中配置。", ErrColor);
            return;
        }

        SetStatus("正在刷新房间列表…", OkColor);
        PublicApiResult<PublicRoomListItemDto[]> res = await PublicServerClient.ListRoomsAsync(_serverUrl, _lifetimeCts.Token).ConfigureAwait(false);
        Post(() =>
        {
            ClearChildren(_roomsListVBox);
            if (!res.Succeeded || res.Data is null)
            {
                SetStatus(res.Error ?? "加载房间列表失败。", ErrColor);
                return;
            }

            if (res.Data.Length == 0)
            {
                SetStatus("当前暂无房间，点击「创建房间」开一局。", OkColor);
                return;
            }

            SetStatus($"共 {res.Data.Length} 个房间", OkColor);
            foreach (PublicRoomListItemDto room in res.Data)
            {
                _roomsListVBox.AddChild(BuildRoomRow(room));
            }
        });
    }

    private Control BuildRoomRow(PublicRoomListItemDto room)
    {
        var card = new PanelContainer { ThemeTypeVariation = "WhiteRowCard" };
        var row = new HBoxContainer();
        row.AddThemeConstantOverride("separation", 12);
        card.AddChild(row);

        var info = new VBoxContainer { SizeFlagsHorizontal = SizeFlags.ExpandFill };
        string lockMark = room.HasPassword ? " [密码]" : string.Empty;
        string stateText = room.State switch
        {
            "playing" => "对局中",
            "waiting" => "等待中",
            _ => "新建",
        };
        var title = new Label
        {
            Text = $"{room.RoomCode} · {room.Name}{lockMark}   ({room.Players}/{room.MaxPlayers} · {stateText})",
        };
        title.AddThemeFontSizeOverride("font_size", 19);
        title.AddThemeColorOverride("font_color", OkColor);
        info.AddChild(title);

        var sub = new Label { Text = "玩法：" + room.Rules.ToSummary() };
        sub.AddThemeFontSizeOverride("font_size", 15);
        sub.AddThemeColorOverride("font_color", InactiveTabText);
        info.AddChild(sub);
        row.AddChild(info);

        string code = room.RoomCode;
        var joinBtn = new Button { Text = "加入", CustomMinimumSize = new Vector2(88, 38), Disabled = room.State == "playing" || room.Players >= room.MaxPlayers };
        joinBtn.Pressed += () => BeginJoinByCode(code, _passwordInput.Text, HandshakeRoles.Player);
        row.AddChild(joinBtn);

        var specBtn = new Button { Text = "观战", CustomMinimumSize = new Vector2(88, 38) };
        specBtn.Pressed += () => BeginJoinByCode(code, _passwordInput.Text, HandshakeRoles.Spectator);
        row.AddChild(specBtn);

        return card;
    }

    private void OnConfirmCreateRoom()
    {
        if (_busy || string.IsNullOrEmpty(_serverUrl))
        {
            return;
        }

        AudioManager.Instance?.PlaySfx(SfxKind.Button);
        MatchRules rules = _rulesSelector.Value;
        ClientSettings.Update(s => s.WithMatchRules(rules));

        string roomName = _createNameInput.Text.Trim();
        string password = _createPasswordInput.Text;
        _createErrorLine.Text = string.Empty;
        _busy = true;
        _connectingOverlay.ShowConnecting("正在创建房间…");

        _ = Task.Run(async () =>
        {
            PublicApiResult<PublicCreateRoomResponseDto> res = await PublicServerClient.CreateRoomAsync(
                _serverUrl,
                roomName,
                password,
                rules,
                _lifetimeCts.Token).ConfigureAwait(false);
            if (!res.Succeeded || res.Data is null)
            {
                Post(() =>
                {
                    _busy = false;
                    _connectingOverlay.HideConnecting();
                    _createErrorLine.Text = res.Error ?? "创建房间失败。";
                });
                return;
            }

            await ConnectAndEnterLobbyAsync(res.Data.Host, res.Data.Port, res.Data.RoomCode, password, HandshakeRoles.Player)
                .ConfigureAwait(false);
        });
    }

    private void BeginJoinByCode(string rawCode, string password, byte role)
    {
        if (_busy || string.IsNullOrEmpty(_serverUrl))
        {
            return;
        }

        string code = RoomCodeGenerator.Normalize(rawCode);
        if (!RoomCodeGenerator.IsValid(code))
        {
            SetStatus("请输入合法的 6 位房间码（不含 0/O/1/I）。", ErrColor);
            return;
        }

        AudioManager.Instance?.PlaySfx(SfxKind.Button);
        _busy = true;
        _connectingOverlay.ShowConnecting(role == HandshakeRoles.Spectator ? "正在加入观战…" : "正在加入房间…");

        _ = Task.Run(async () =>
        {
            PublicApiResult<PublicJoinRoomResponseDto> preflight = await PublicServerClient.JoinRoomPreflightAsync(
                _serverUrl,
                code,
                password,
                role,
                _lifetimeCts.Token).ConfigureAwait(false);
            if (!preflight.Succeeded || preflight.Data is null)
            {
                Post(() =>
                {
                    _busy = false;
                    _connectingOverlay.HideConnecting();
                    SetStatus(preflight.Error ?? "加入校验失败。", ErrColor);
                });
                return;
            }

            await ConnectAndEnterLobbyAsync(preflight.Data.Host, preflight.Data.Port, preflight.Data.RoomCode, password, role)
                .ConfigureAwait(false);
        });
    }

    private async Task ConnectAndEnterLobbyAsync(string host, int port, string roomCode, string password, byte role)
    {
        IPAddress? address = await PublicServerClient.ResolveHostAddressAsync(host, _lifetimeCts.Token).ConfigureAwait(false);
        if (address is null)
        {
            Post(() =>
            {
                _busy = false;
                _connectingOverlay.HideConnecting();
                SetStatus($"无法解析游戏服务器地址：{host}", ErrColor);
            });
            return;
        }

        var endpoint = new IPEndPoint(address, port);
        var candidate = new RoomCandidate(
            endpoint,
            roomCode,
            roomCode,
            "Server",
            0,
            4,
            (ushort)port,
            ProtocolVersion.Value,
            RulesVersion.Value,
            Startup.Content.ContentHash,
            10,
            password.Length > 0,
            false,
            true,
            string.Empty,
            0)
        {
            EndPoints = [endpoint],
        };

        var lobby = new LobbyClient(role, Startup.Content);
        RoomJoinResult result = await lobby.JoinCandidateAsync(candidate, password, _lifetimeCts.Token).ConfigureAwait(false);
        if (result.Status != RoomJoinStatus.Joined)
        {
            _ = lobby.DisposeAsync();
            string reason = result.Status == RoomJoinStatus.Rejected
                ? RejectReasonTexts.Describe(result.RejectReason)
                : "连接失败：" + (result.FailureReason ?? "未知错误");
            Post(() =>
            {
                _busy = false;
                _connectingOverlay.HideConnecting();
                _createPanel.Visible = false;
                SetStatus(reason, ErrColor);
            });
            return;
        }

        Post(() =>
        {
            _busy = false;
            _connectingOverlay.HideConnecting();
            Startup.ReturnToPublicRoom = true;
            Startup.PublicLobbyRoomCode = roomCode;
            Startup.SetPendingReturnLobby(lobby);
            Error error = GetTree().ChangeSceneToFile(NetworkLobbyScenePath);
            if (error != Error.Ok)
            {
                _ = lobby.DisposeAsync();
                SetStatus($"进入大厅失败：{error}", ErrColor);
            }
        });
    }

    private async Task RefreshReplaysAsync()
    {
        if (string.IsNullOrEmpty(_serverUrl))
        {
            SetStatus("未配置公网服务器。", ErrColor);
            return;
        }

        string filter = _replayFilterInput.Text.Trim();
        SetStatus("正在加载服务器回放…", OkColor);
        PublicApiResult<PublicReplayListItemDto[]> res = await PublicServerClient.ListReplaysAsync(_serverUrl, filter, 30, _lifetimeCts.Token).ConfigureAwait(false);
        Post(() =>
        {
            ClearChildren(_replaysListVBox);
            if (!res.Succeeded || res.Data is null)
            {
                SetStatus(res.Error ?? "获取回放列表失败。", ErrColor);
                return;
            }

            if (res.Data.Length == 0)
            {
                SetStatus("服务器暂无匹配回放。", OkColor);
                return;
            }

            SetStatus($"共 {res.Data.Length} 局服务器回放", OkColor);
            foreach (PublicReplayListItemDto item in res.Data)
            {
                _replaysListVBox.AddChild(BuildReplayRow(item));
            }
        });
    }

    private Control BuildReplayRow(PublicReplayListItemDto item)
    {
        var card = new PanelContainer { ThemeTypeVariation = "WhiteRowCard" };
        var row = new HBoxContainer();
        row.AddThemeConstantOverride("separation", 12);
        card.AddChild(row);

        var info = new VBoxContainer { SizeFlagsHorizontal = SizeFlags.ExpandFill };
        string state = item.Completed ? "完整" : "未完成";
        string time = item.CreatedAt.ToLocalTime().ToString("yyyy-MM-dd HH:mm");
        var title = new Label { Text = $"{time} · 房 {item.RoomCode} · {state} ({item.Size / 1024.0:F1} KB)" };
        title.AddThemeFontSizeOverride("font_size", 18);
        title.AddThemeColorOverride("font_color", OkColor);
        info.AddChild(title);

        var players = new Label { Text = "玩家：" + string.Join(" / ", item.Players) };
        players.AddThemeFontSizeOverride("font_size", 15);
        players.AddThemeColorOverride("font_color", InactiveTabText);
        info.AddChild(players);
        row.AddChild(info);

        string id = item.Id;
        var btn = new Button { Text = "下载并播放", CustomMinimumSize = new Vector2(132, 38) };
        btn.Pressed += () => BeginDownloadAndPlay(id);
        row.AddChild(btn);

        return card;
    }

    private void BeginDownloadAndPlay(string replayId)
    {
        if (_busy || string.IsNullOrEmpty(_serverUrl))
        {
            return;
        }

        AudioManager.Instance?.PlaySfx(SfxKind.Button);
        _busy = true;
        _connectingOverlay.ShowConnecting("正在下载回放…");
        string replayDir = ProjectSettings.GlobalizePath("user://replays");

        _ = Task.Run(async () =>
        {
            PublicApiResult<string> res = await PublicServerClient.DownloadReplayAsync(_serverUrl, replayId, replayDir, _lifetimeCts.Token).ConfigureAwait(false);
            Post(() =>
            {
                _busy = false;
                _connectingOverlay.HideConnecting();
                if (!res.Succeeded || string.IsNullOrEmpty(res.Data))
                {
                    SetStatus(res.Error ?? "下载回放失败。", ErrColor);
                    return;
                }

                Startup.SetReplayFilePath(res.Data);
                Startup.ReplayFromPicker = true;
                Startup.ReturnToPublicRoom = true;
                Error error = GetTree().ChangeSceneToFile(Startup.ReplayScenePath);
                if (error != Error.Ok)
                {
                    Startup.ReplayFromPicker = false;
                    SetStatus($"打开回放失败：{error}", ErrColor);
                }
            });
        });
    }

    private void StyleTab(Button button, bool active)
    {
        var style = new StyleBoxFlat
        {
            BgColor = active ? ActiveTabBg : InactiveTabBg,
            BorderColor = active ? OkColor : new Color(0.816f, 0.902f, 0.863f, 1f),
        };
        style.SetBorderWidthAll(1);
        style.SetCornerRadiusAll(10);
        button.AddThemeStyleboxOverride("normal", style);
        button.AddThemeStyleboxOverride("hover", style);
        button.AddThemeStyleboxOverride("pressed", style);
        button.AddThemeStyleboxOverride("focus", new StyleBoxEmpty());
        button.AddThemeColorOverride("font_color", active ? ActiveTabText : InactiveTabText);
        button.AddThemeColorOverride("font_hover_color", active ? ActiveTabText : OkColor);
    }

    private void SetStatus(string text, Color color)
    {
        _statusLine.Text = text;
        _statusLine.AddThemeColorOverride("font_color", color);
    }

    private static void ClearChildren(Node node)
    {
        foreach (Node child in node.GetChildren())
        {
            child.QueueFree();
        }
    }

    private void Post(Action action)
    {
        try
        {
            Callable.From(() =>
            {
                if (GodotObject.IsInstanceValid(this))
                {
                    action();
                }
            }).CallDeferred();
        }
        catch (ObjectDisposedException)
        {
        }
    }
}
