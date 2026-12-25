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
/// 房间码查找/密码输入/回放筛选收纳于右上角放大镜弹层，保持列表区简洁；
/// 建房/加入/观战通过 HTTP 预检后直接复用 <see cref="LobbyClient"/> + <c>UI/NetworkLobby.tscn</c> + <c>LanGame.tscn</c>；
/// 回放 Tab 走一次性 token 下载到 <c>user://replays/</c> 后切入现有 <c>ReplayPlayer.tscn</c>。
/// </summary>
public partial class PublicRoom : Control
{
    private const string StartupScenePath = "res://Startup.tscn";
    private const string NetworkLobbyScenePath = "res://UI/NetworkLobby.tscn";

    private static readonly Color Emerald = new(0.106f, 0.478f, 0.345f, 1f);
    private static readonly Color EmeraldDark = new(0.067f, 0.420f, 0.294f, 1f);
    private static readonly Color EmeraldLight = new(0.145f, 0.569f, 0.416f, 1f);
    private static readonly Color IceCyan = new(0.400f, 0.890f, 0.933f, 0.95f);
    private static readonly Color InactiveBg = new(0.937f, 0.969f, 0.953f, 1f);
    private static readonly Color InactiveBorder = new(0.816f, 0.902f, 0.863f, 1f);
    private static readonly Color InactiveText = new(0.208f, 0.388f, 0.322f, 1f);
    private static readonly Color ErrColor = new(0.78f, 0.24f, 0.20f, 1f);

    private readonly CancellationTokenSource _lifetimeCts = new();
    private string _serverUrl = string.Empty;
    private string _roomFilterCode = string.Empty;
    private string _replayFilterCode = string.Empty;
    private bool _onReplaysTab;
    private bool _busy;

    private Button _roomsTabButton = null!;
    private Button _replaysTabButton = null!;
    private Button _clearFilterButton = null!;
    private Button _searchButton = null!;
    private Label _serverUrlLabel = null!;
    private Label _statusLine = null!;
    private Control _roomsPane = null!;
    private Control _replaysPane = null!;
    private VBoxContainer _roomsListVBox = null!;
    private VBoxContainer _replaysListVBox = null!;
    private Control _searchPanel = null!;
    private Label _searchTitle = null!;
    private LineEdit _searchCodeInput = null!;
    private LineEdit _searchPasswordInput = null!;
    private Label _searchErrorLine = null!;
    private Button _searchJoinButton = null!;
    private Button _searchSpectateButton = null!;
    private Button _searchFilterButton = null!;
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
        _clearFilterButton = GetNode<Button>("%ClearFilterButton");
        _searchButton = GetNode<Button>("%SearchButton");
        _serverUrlLabel = GetNode<Label>("%ServerUrlLabel");
        _statusLine = GetNode<Label>("%StatusLine");
        _roomsPane = GetNode<Control>("%RoomsPane");
        _replaysPane = GetNode<Control>("%ReplaysPane");
        _roomsListVBox = GetNode<VBoxContainer>("%RoomsListVBox");
        _replaysListVBox = GetNode<VBoxContainer>("%ReplaysListVBox");
        _searchPanel = GetNode<Control>("%SearchPanel");
        _searchTitle = GetNode<Label>("%SearchTitle");
        _searchCodeInput = GetNode<LineEdit>("%SearchCodeInput");
        _searchPasswordInput = GetNode<LineEdit>("%SearchPasswordInput");
        _searchErrorLine = GetNode<Label>("%SearchErrorLine");
        _searchJoinButton = GetNode<Button>("%SearchJoinButton");
        _searchSpectateButton = GetNode<Button>("%SearchSpectateButton");
        _searchFilterButton = GetNode<Button>("%SearchFilterButton");
        _createPanel = GetNode<Control>("%CreatePanel");
        _createNameInput = GetNode<LineEdit>("%CreateNameInput");
        _createPasswordInput = GetNode<LineEdit>("%CreatePasswordInput");
        _createErrorLine = GetNode<Label>("%CreateErrorLine");
        _connectingOverlay = GetNode<ConnectingOverlay>("%ConnectingOverlay");

        ClientSettingsData profile = ClientSettings.Current;
        _serverUrl = profile.PublicServerUrl;
        _serverUrlLabel.Text = string.IsNullOrEmpty(_serverUrl) ? "服务器：未配置" : $"服务器：{_serverUrl}";
        _createNameInput.Text = string.IsNullOrWhiteSpace(profile.PlayerName) ? "玩家 的房间" : profile.PlayerName + " 的房间";

        _searchButton.Icon = CreateMagnifierIcon(24, Colors.White);
        StyleFlatButton(_clearFilterButton, active: false, padH: 10, padV: 4, radius: 8);
        StyleFlatButton(_searchJoinButton, active: true, padH: 14, padV: 6, radius: 8);
        StyleFlatButton(_searchSpectateButton, active: true, padH: 14, padV: 6, radius: 8);
        StyleFlatButton(_searchFilterButton, active: false, padH: 14, padV: 6, radius: 8);
        StyleFlatButton(GetNode<Button>("%SearchCancelButton"), active: false, padH: 14, padV: 6, radius: 8);
        StyleFlatButton(GetNode<Button>("%CreateCancelButton"), active: false, padH: 18, padV: 8, radius: 10);
        UpdateSearchButtonVisual();

        VBoxContainer createForm = GetNode<VBoxContainer>("%CreateForm");
        _rulesSelector = new MatchRulesSelector { Value = profile.ToMatchRules() };
        createForm.AddChild(_rulesSelector);
        createForm.MoveChild(_rulesSelector, _createErrorLine.GetIndex());

        _roomsTabButton.Pressed += () => SwitchTab(replays: false);
        _replaysTabButton.Pressed += () => SwitchTab(replays: true);
        _searchButton.Pressed += () => OpenSearchPanel(prefillCode: null, focusPassword: false);
        _clearFilterButton.Pressed += OnClearFilterPressed;
        GetNode<Button>("%RefreshButton").Pressed += OnRefreshPressed;
        GetNode<Button>("%BackButton").Pressed += OnBackPressed;
        GetNode<Button>("%CreateRoomButton").Pressed += OnOpenCreatePanel;
        GetNode<Button>("%CreateConfirmButton").Pressed += OnConfirmCreateRoom;
        GetNode<Button>("%CreateCancelButton").Pressed += () => _createPanel.Visible = false;

        _searchJoinButton.Pressed += () => OnSearchAction(HandshakeRoles.Player);
        _searchSpectateButton.Pressed += () => OnSearchAction(HandshakeRoles.Spectator);
        _searchFilterButton.Pressed += OnSearchApplyFilter;
        GetNode<Button>("%SearchCancelButton").Pressed += () => _searchPanel.Visible = false;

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
        StyleFlatButton(_roomsTabButton, active: !replays, padH: 16, padV: 6, radius: 10);
        StyleFlatButton(_replaysTabButton, active: replays, padH: 16, padV: 6, radius: 10);
        UpdateSearchButtonVisual();
        SetStatus(string.Empty, EmeraldDark);

        if (replays)
        {
            _ = RefreshReplaysAsync();
        }
        else
        {
            _ = RefreshRoomsAsync();
        }
    }

    private void OpenSearchPanel(string? prefillCode, bool focusPassword)
    {
        AudioManager.Instance?.PlaySfx(SfxKind.Button);
        _searchErrorLine.Text = string.Empty;
        if (_onReplaysTab)
        {
            _searchTitle.Text = "筛选服务器回放";
            _searchCodeInput.Text = _replayFilterCode;
            _searchPasswordInput.Visible = false;
            _searchJoinButton.Visible = false;
            _searchSpectateButton.Visible = false;
            _searchFilterButton.Text = "应用筛选";
        }
        else
        {
            _searchTitle.Text = string.IsNullOrEmpty(prefillCode) ? "查找 / 加入房间" : $"进入房间 {prefillCode}";
            _searchCodeInput.Text = prefillCode ?? _roomFilterCode;
            _searchPasswordInput.Text = string.Empty;
            _searchPasswordInput.Visible = true;
            _searchJoinButton.Visible = true;
            _searchSpectateButton.Visible = true;
            _searchFilterButton.Text = "按码筛选";
        }

        _searchPanel.Visible = true;
        if (focusPassword && _searchPasswordInput.Visible)
        {
            _searchPasswordInput.GrabFocus();
        }
        else
        {
            _searchCodeInput.GrabFocus();
        }
    }

    private void OnSearchAction(byte role)
    {
        string code = RoomCodeGenerator.Normalize(_searchCodeInput.Text);
        if (!RoomCodeGenerator.IsValid(code))
        {
            _searchErrorLine.Text = "请输入合法的 6 位房间码（不含 0/O/1/I）。";
            return;
        }

        _searchPanel.Visible = false;
        BeginJoinByCode(code, _searchPasswordInput.Text, role);
    }

    private void OnSearchApplyFilter()
    {
        string raw = RoomCodeGenerator.Normalize(_searchCodeInput.Text);
        if (raw.Length > 0 && !RoomCodeGenerator.IsValid(raw))
        {
            _searchErrorLine.Text = "请输入合法的 6 位房间码，或留空显示全部。";
            return;
        }

        _searchPanel.Visible = false;
        if (_onReplaysTab)
        {
            _replayFilterCode = raw;
            UpdateSearchButtonVisual();
            _ = RefreshReplaysAsync();
        }
        else
        {
            _roomFilterCode = raw;
            UpdateSearchButtonVisual();
            _ = RefreshRoomsAsync();
        }
    }

    private void OnClearFilterPressed()
    {
        AudioManager.Instance?.PlaySfx(SfxKind.Button);
        if (_onReplaysTab)
        {
            _replayFilterCode = string.Empty;
            UpdateSearchButtonVisual();
            _ = RefreshReplaysAsync();
        }
        else
        {
            _roomFilterCode = string.Empty;
            UpdateSearchButtonVisual();
            _ = RefreshRoomsAsync();
        }
    }

    private void UpdateSearchButtonVisual()
    {
        string activeFilter = _onReplaysTab ? _replayFilterCode : _roomFilterCode;
        bool hasFilter = !string.IsNullOrEmpty(activeFilter);
        _clearFilterButton.Visible = hasFilter;
        _clearFilterButton.Text = hasFilter ? $"清除:{activeFilter}" : "清除筛选";

        StyleFlatButton(_searchButton, active: true, padH: 8, padV: 8, radius: 10, highlightBorder: hasFilter);
        _searchButton.TooltipText = hasFilter ? $"当前筛选：{activeFilter}（点击修改）" : "查找 / 筛选";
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

        SetStatus("正在刷新房间列表…", EmeraldDark);
        PublicApiResult<PublicRoomListItemDto[]> res = await PublicServerClient.ListRoomsAsync(_serverUrl, _lifetimeCts.Token).ConfigureAwait(false);
        Post(() =>
        {
            ClearChildren(_roomsListVBox);
            if (!res.Succeeded || res.Data is null)
            {
                SetStatus(res.Error ?? "加载房间列表失败。", ErrColor);
                return;
            }

            IEnumerable<PublicRoomListItemDto> filtered = string.IsNullOrEmpty(_roomFilterCode)
                ? res.Data
                : res.Data.Where(r => string.Equals(r.RoomCode, _roomFilterCode, StringComparison.OrdinalIgnoreCase));
            PublicRoomListItemDto[] rows = filtered.ToArray();

            if (rows.Length == 0)
            {
                SetStatus(
                    string.IsNullOrEmpty(_roomFilterCode)
                        ? "当前暂无房间，点击底部「创建房间」开一局。"
                        : $"未找到房间 {_roomFilterCode}。",
                    EmeraldDark);
                return;
            }

            SetStatus($"共 {rows.Length} 个房间", EmeraldDark);
            foreach (PublicRoomListItemDto room in rows)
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
        title.AddThemeColorOverride("font_color", EmeraldDark);
        info.AddChild(title);

        var sub = new Label { Text = "玩法：" + room.Rules.ToSummary() };
        sub.AddThemeFontSizeOverride("font_size", 15);
        sub.AddThemeColorOverride("font_color", InactiveText);
        info.AddChild(sub);
        row.AddChild(info);

        string code = room.RoomCode;
        bool hasPassword = room.HasPassword;
        var joinBtn = new Button
        {
            Text = "加入",
            CustomMinimumSize = new Vector2(88, 38),
            SizeFlagsVertical = SizeFlags.ShrinkCenter,
            Disabled = room.State == "playing" || room.Players >= room.MaxPlayers,
            FocusMode = FocusModeEnum.None,
            MouseDefaultCursorShape = CursorShape.PointingHand,
        };
        StyleFlatButton(joinBtn, active: !joinBtn.Disabled, padH: 14, padV: 6, radius: 8);
        joinBtn.Pressed += () =>
        {
            if (hasPassword)
            {
                OpenSearchPanel(code, focusPassword: true);
            }
            else
            {
                BeginJoinByCode(code, string.Empty, HandshakeRoles.Player);
            }
        };
        row.AddChild(joinBtn);

        var specBtn = new Button
        {
            Text = "观战",
            CustomMinimumSize = new Vector2(88, 38),
            SizeFlagsVertical = SizeFlags.ShrinkCenter,
            FocusMode = FocusModeEnum.None,
            MouseDefaultCursorShape = CursorShape.PointingHand,
        };
        StyleFlatButton(specBtn, active: true, padH: 14, padV: 6, radius: 8);
        specBtn.Pressed += () =>
        {
            if (hasPassword)
            {
                OpenSearchPanel(code, focusPassword: true);
            }
            else
            {
                BeginJoinByCode(code, string.Empty, HandshakeRoles.Spectator);
            }
        };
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

        SetStatus("正在加载服务器回放…", EmeraldDark);
        PublicApiResult<PublicReplayListItemDto[]> res = await PublicServerClient.ListReplaysAsync(_serverUrl, _replayFilterCode, 30, _lifetimeCts.Token).ConfigureAwait(false);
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
                SetStatus(
                    string.IsNullOrEmpty(_replayFilterCode) ? "服务器暂无回放。" : $"未找到房间 {_replayFilterCode} 的回放。",
                    EmeraldDark);
                return;
            }

            SetStatus($"共 {res.Data.Length} 局服务器回放", EmeraldDark);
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
        title.AddThemeColorOverride("font_color", EmeraldDark);
        info.AddChild(title);

        var players = new Label { Text = "玩家：" + string.Join(" / ", item.Players) };
        players.AddThemeFontSizeOverride("font_size", 15);
        players.AddThemeColorOverride("font_color", InactiveText);
        info.AddChild(players);
        row.AddChild(info);

        string id = item.Id;
        var btn = new Button
        {
            Text = "下载并播放",
            CustomMinimumSize = new Vector2(126, 38),
            SizeFlagsVertical = SizeFlags.ShrinkCenter,
            FocusMode = FocusModeEnum.None,
            MouseDefaultCursorShape = CursorShape.PointingHand,
        };
        StyleFlatButton(btn, active: true, padH: 14, padV: 6, radius: 8);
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

    private static void StyleFlatButton(
        Button button,
        bool active,
        int padH,
        int padV,
        int radius,
        bool highlightBorder = false)
    {
        StyleBoxFlat Make(Color bg, Color border, int bw)
        {
            var box = new StyleBoxFlat
            {
                BgColor = bg,
                BorderColor = border,
                ContentMarginLeft = padH,
                ContentMarginRight = padH,
                ContentMarginTop = padV,
                ContentMarginBottom = padV,
                CornerDetail = 8,
            };
            box.SetBorderWidthAll(bw);
            box.SetCornerRadiusAll(radius);
            return box;
        }

        Color borderColor = highlightBorder ? IceCyan : (active ? EmeraldDark : InactiveBorder);
        int borderWidth = highlightBorder ? 2 : 1;
        button.AddThemeStyleboxOverride("normal", Make(active ? Emerald : InactiveBg, borderColor, borderWidth));
        button.AddThemeStyleboxOverride("hover", Make(active ? EmeraldLight : new Color(0.878f, 0.945f, 0.922f, 1f), IceCyan, borderWidth));
        button.AddThemeStyleboxOverride("pressed", Make(active ? EmeraldDark : new Color(0.820f, 0.910f, 0.875f, 1f), borderColor, borderWidth));
        button.AddThemeStyleboxOverride("disabled", Make(InactiveBg, InactiveBorder, 1));
        button.AddThemeStyleboxOverride("focus", new StyleBoxEmpty());

        Color text = active ? Colors.White : InactiveText;
        button.AddThemeColorOverride("font_color", text);
        button.AddThemeColorOverride("font_hover_color", active ? Colors.White : EmeraldDark);
        button.AddThemeColorOverride("font_pressed_color", text);
        button.AddThemeColorOverride("font_disabled_color", new Color(0.45f, 0.54f, 0.51f, 0.85f));
    }

    /// <summary>生成抗锯齿放大镜图标贴图，高分屏下保持锐利。</summary>
    private static ImageTexture CreateMagnifierIcon(int size, Color color)
    {
        var image = Image.CreateEmpty(size, size, false, Image.Format.Rgba8);
        float cx = size * 0.42f;
        float cy = size * 0.42f;
        float rOuter = size * 0.27f;
        float rInner = rOuter - size * 0.095f;
        float hx0 = cx + rOuter * 0.68f;
        float hy0 = cy + rOuter * 0.68f;
        float hx1 = size * 0.84f;
        float hy1 = size * 0.84f;
        float halfThick = size * 0.058f;

        for (int y = 0; y < size; y++)
        {
            for (int x = 0; x < size; x++)
            {
                float px = x + 0.5f;
                float py = y + 0.5f;
                float dist = MathF.Sqrt((px - cx) * (px - cx) + (py - cy) * (py - cy));
                float ringAlpha = Math.Clamp(Math.Min(rOuter + 0.5f - dist, dist - (rInner - 0.5f)), 0f, 1f);

                float ldx = hx1 - hx0;
                float ldy = hy1 - hy0;
                float t = Math.Clamp(((px - hx0) * ldx + (py - hy0) * ldy) / (ldx * ldx + ldy * ldy), 0f, 1f);
                float segDist = MathF.Sqrt((px - (hx0 + t * ldx)) * (px - (hx0 + t * ldx)) + (py - (hy0 + t * ldy)) * (py - (hy0 + t * ldy)));
                float handleAlpha = Math.Clamp(halfThick + 0.5f - segDist, 0f, 1f);

                float alpha = Math.Max(ringAlpha, handleAlpha);
                image.SetPixel(x, y, new Color(color.R, color.G, color.B, color.A * alpha));
            }
        }

        return ImageTexture.CreateFromImage(image);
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
