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
/// 房主窗口（T-2c §4 D5）：宿主已由 <see cref="Startup"/> 的 <c>--host</c> 分支或房间列表「创建房间」启动，
/// 本场景只做房主客户端本身——建一个玩家角色（<see cref="HandshakeRoles.Player"/>）的 <see cref="LobbyClient"/>，用
/// <see cref="RoomCandidate.CreateLocal"/> 伪造成发现来的候选自加入（走与远端同一套握手与读循环），
/// <c>Joined</c> 后才起发现应答并按大厅态刷新人数/准备位与 Start；<c>Playing</c> 时把连接移交
/// <c>LanMatch</c> 并切牌桌。失败一律一行 stderr + <c>Quit(1)</c>，不做重试与降级（T-5 §1）。
/// 中文经 <see cref="UiFont.Apply"/>；不读权威态，只消费大厅事件与握手结果。
/// </summary>
public partial class LanHost : Control
{
    /// <summary>对局场景（由 U5 产出）；本类只按字符串切场景，不引用其脚本类型。</summary>
    private const string LanGameScenePath = "res://LanGame.tscn";

    /// <summary>失败行前缀：一行 stderr，保持 T-5 §1 的退出码契约。</summary>
    private const string FailurePrefix = "LAN HOST FAILED: ";

    /// <summary>自加入等待 Welcome 的上限秒数；超时即失败退出。</summary>
    private const double WelcomeTimeoutSeconds = 5.0;

    /// <summary>房主座：自加入拿到的座位必须等于它。</summary>
    private const byte HostSeat = 0;

    private LanHostMode? _mode;
    private LanHostOptions? _options;
    private LobbyClient? _lobby;
    private LobbyStatePayload? _lastLobbyState;
    private SeatProfileEntry[]? _lastSeatProfiles;
    private double _welcomeElapsed;
    private bool _joined;
    private bool _failed;
    private bool _matchTaken;
    private bool _leaving;

    private static readonly Color SwitchOnColor = new(0.322f, 0.820f, 0.588f, 1f);
    private static readonly Color SwitchOffColor = new(0.58f, 0.68f, 0.64f, 1f);

    private Label _title = null!;
    private Label _roomLine = null!;
    private Label _statusLine = null!;
    private Label _spectatorCountLabel = null!;
    private Label _omniscientStateLabel = null!;
    private Button _startButton = null!;
    private ToggleSwitch _omniscientToggle = null!;
    private Button _backButton = null!;
    private ConnectingOverlay _connectingOverlay = null!;
    private readonly LobbySeatSlot[] _seatSlots = new LobbySeatSlot[4];

    /// <summary>装配节点、接信号，并按已启动的宿主自加入。</summary>
    public override void _Ready()
    {
        UiFont.Apply(this);

        _title = GetNode<Label>("%Title");
        _roomLine = GetNode<Label>("%RoomLine");
        _statusLine = GetNode<Label>("%StatusLine");
        _spectatorCountLabel = GetNode<Label>("%SpectatorCountLabel");
        _omniscientStateLabel = GetNode<Label>("%OmniscientStateLabel");
        _startButton = GetNode<Button>("%StartButton");
        _omniscientToggle = GetNode<ToggleSwitch>("%OmniscientToggle");
        _backButton = GetNode<Button>("%BackButton");
        _connectingOverlay = GetNode<ConnectingOverlay>("%ConnectingOverlay");
        for (int index = 0; index < _seatSlots.Length; index++)
        {
            _seatSlots[index] = GetNode<LobbySeatSlot>($"%SeatSlot{index}");
        }

        _title.Text = "局域网房主";
        _startButton.Text = "开始对局";
        _spectatorCountLabel.Text = "观战人数：0";
        _startButton.Disabled = true;

        _omniscientToggle.SyncPressed(false);
        UpdateOmniscientLabel(false);
        _omniscientToggle.Toggled += OnOmniscientToggled;
        _startButton.Pressed += OnStartPressed;
        _backButton.Pressed += OnBackPressed;

        AudioManager.Instance?.PlayBgm(BgmKind.MainMenu);
        RefreshSeatSlots();

        _options = Startup.HostOptions;
        _mode = Startup.HostMode;
        if (_options is null || _mode is null)
        {
            Fail("宿主未启动。");
            return;
        }

        string roomCodePart = _options.RoomCode.Length == 0 ? string.Empty : "   房间码：" + _options.RoomCode;
        string passwordPart = _options.Password.Length > 0 ? "已设" : "无";
        MatchRules roomRules = _options.Rules ?? MatchRules.FromContent(Startup.Content);
        _roomLine.Text = "房间名：" + _options.RoomName
            + roomCodePart
            + "   密码：" + passwordPart
            + "   玩法：" + roomRules.FormatSummary();
        _statusLine.Text = "正在自加入…";
        _connectingOverlay.ShowConnecting("正在建立房主大厅…");

        LobbyClient? returned = Startup.TakePendingReturnLobby();
        if (returned is not null && returned.Connection is { IsOpen: true })
        {
            _lobby = returned;
            _joined = true;
            _connectingOverlay.HideConnecting();
            returned.Joined += OnJoined;
            returned.Rejected += OnRejected;
            returned.Failed += OnFailed;
            returned.LobbyChanged += OnLobbyChanged;
            returned.SeatProfilesChanged += OnSeatProfilesChanged;
            returned.Closed += OnClosed;
            returned.SendReturnToLobby();
            _lastSeatProfiles = returned.SeatProfiles;
            LobbyStatePayload returnedState = returned.Lobby ?? new LobbyStatePayload(LobbyStates.Waiting, 1, 4, 0, HostSeat);
            OnLobbyChanged(returnedState);
            return;
        }

        if (returned is not null)
        {
            _ = returned.DisposeAsync();
        }

        LobbyClient lobby;
        try
        {
            lobby = new LobbyClient(HandshakeRoles.Player, Startup.Content);
        }
        catch (Exception exception)
        {
            Fail("内容目录加载失败：" + exception.GetType().Name + ": " + exception.Message);
            return;
        }

        _lobby = lobby;
        lobby.Joined += OnJoined;
        lobby.Rejected += OnRejected;
        lobby.Failed += OnFailed;
        lobby.LobbyChanged += OnLobbyChanged;
        lobby.SeatProfilesChanged += OnSeatProfilesChanged;
        lobby.Closed += OnClosed;

        _ = SelfJoinAsync();
    }

    public override void _UnhandledInput(InputEvent @event)
    {
        if (@event.IsActionPressed("ui_cancel"))
        {
            GetViewport().SetInputAsHandled();
            OnBackPressed();
        }
    }

    /// <summary>自加入超时计时：5 秒内没有 Welcome 即失败退出（不重试）。</summary>
    /// <param name="delta">距上一帧的秒数。</param>
    public override void _Process(double delta)
    {
        if (_joined || _failed || _matchTaken || _leaving)
        {
            return;
        }

        _welcomeElapsed += delta;
        if (_welcomeElapsed >= WelcomeTimeoutSeconds)
        {
            Fail("5 秒内未收到 Welcome。");
        }
    }

    /// <summary>未移交对局时释放大厅与连接；已移交的连接归 <c>LanMatch</c>，本场景不再碰。</summary>
    public override void _ExitTree()
    {
        LobbyClient? lobby = _lobby;
        _lobby = null;
        if (lobby is not null)
        {
            _ = lobby.DisposeAsync();
        }
    }

    /// <summary>全知观战开关：仅 Waiting 期生效（D-M2-45），改后由宿主在下一拍重发大厅态。</summary>
    /// <param name="pressed">按钮是否按下。</param>
    private void OnOmniscientToggled(bool pressed)
    {
        AudioManager.Instance?.PlaySfx(SfxKind.Button);
        if (_mode is null)
        {
            return;
        }

        bool applied = _mode.TryUpdateLobbySettings(null, pressed);
        UpdateOmniscientLabel(pressed);
        _statusLine.Text = applied
            ? (pressed ? "已开启全知观战。" : "已关闭全知观战。")
            : "对局已开始，设置未生效。";
    }

    private void UpdateOmniscientLabel(bool enabled)
    {
        _omniscientStateLabel.Text = enabled ? "开启" : "关闭";
        _omniscientStateLabel.AddThemeColorOverride("font_color", enabled ? SwitchOnColor : SwitchOffColor);
    }

    /// <summary>开局（verb 6）：只在 Waiting 且至少 1 人时可用，发送后等大厅态转过 Playing。</summary>
    private void OnStartPressed()
    {
        AudioManager.Instance?.PlaySfx(SfxKind.Button);
        if (_failed || _matchTaken)
        {
            return;
        }

        _lobby?.SendStart();
        _statusLine.Text = "已请求开局，等待大厅切换。";
    }

    /// <summary>停止宿主并返回局域网房间列表。</summary>
    private void OnBackPressed()
    {
        if (_leaving || _matchTaken)
        {
            return;
        }

        _leaving = true;
        AudioManager.Instance?.PlaySfx(SfxKind.Button);

        LobbyClient? lobby = _lobby;
        _lobby = null;
        if (lobby is not null)
        {
            _ = lobby.DisposeAsync();
        }

        LanHostMode? mode = _mode;
        _mode = null;
        Startup.ClearHost();
        if (mode is not null)
        {
            _ = mode.DisposeAsync();
        }

        Startup.LanUiMode = LanUiMode.Browse;
        Error sceneError = GetTree().ChangeSceneToFile(Startup.NetworkLobbyScenePath);
        if (sceneError != Error.Ok)
        {
            GD.PrintErr(FailurePrefix + "返回局域网房间列表失败：" + sceneError.ToString());
        }
    }

    /// <summary>自加入：本地端点 + 房主房间码 + 进程级内容哈希，走与远端相同的加入路径。</summary>
    private async Task SelfJoinAsync()
    {
        LobbyClient? lobby = _lobby;
        LanHostOptions? options = _options;
        if (lobby is null || options is null)
        {
            return;
        }

        try
        {
            var endpoint = new IPEndPoint(IPAddress.Loopback, options.GamePort);
            RoomCandidate candidate = RoomCandidate.CreateLocal(
                endpoint,
                options.RoomCode,
                Startup.Content.ContentHash,
                ProtocolVersion.Value,
                RulesVersion.Value,
                (byte)LanHostOptions.TickRate);

            RoomJoinResult result = await lobby
                .JoinCandidateAsync(candidate, options.Password, CancellationToken.None)
                .ConfigureAwait(false);
            if (result.Status != RoomJoinStatus.Joined)
            {
                PostToMainThread(() => Fail("自加入失败：" + Describe(result)));
            }
        }
        catch (Exception exception)
        {
            PostToMainThread(() => Fail("自加入异常：" + exception.GetType().Name + ": " + exception.Message));
        }
    }

    /// <summary>收到 Welcome：核对座位、起发现应答；发现端口失败即「READY 后紧跟 FAILED」退 1。</summary>
    /// <param name="welcome">握手结果。</param>
    private void OnJoined(WelcomeMessage welcome) =>
        PostToMainThread(() =>
        {
            if (_failed || _leaving)
            {
                return;
            }

            _joined = true;
            _connectingOverlay.HideConnecting();
            if (welcome.SelfSeat != HostSeat)
            {
                Fail("房主座位不是 " + HostSeat.ToString() + "（selfSeat=" + welcome.SelfSeat.ToString() + "）。");
                return;
            }

            try
            {
                _mode?.BeginAdvertising();
            }
            catch (Exception exception)
            {
                Fail("发现端口启动失败：" + exception.Message);
                return;
            }

            _statusLine.Text = "已加入（座位 " + welcome.SelfSeat.ToString() + "），等待玩家加入。";
            RefreshSeatSlots();
        });

    private void OnRejected(byte reason) =>
        PostToMainThread(() =>
        {
            if (_leaving)
            {
                return;
            }

            Fail("自加入被拒绝（原因 " + reason.ToString() + "）。");
        });

    private void OnFailed(string reason) =>
        PostToMainThread(() =>
        {
            if (_leaving)
            {
                return;
            }

            Fail("自加入失败：" + reason);
        });

    private void OnSeatProfilesChanged(SeatProfileEntry[] profiles) =>
        PostToMainThread(() =>
        {
            if (_failed || _matchTaken || _leaving)
            {
                return;
            }

            _lastSeatProfiles = profiles;
            RefreshSeatSlots();
            if (_lastLobbyState is { } latest)
            {
                _startButton.Disabled = latest.State != LobbyStates.Waiting
                    || latest.Players < 1
                    || !AreAllNonHostPlayersReady(latest);
            }
        });

    private void OnClosed() =>
        PostToMainThread(() =>
        {
            if (_matchTaken || _failed || _leaving)
            {
                return;
            }

            if (!_joined)
            {
                Fail("自加入未完成，连接已关闭。");
                return;
            }

            _startButton.Disabled = true;
            _statusLine.Text = "与宿主的连接已断开。";
        });

    /// <summary>
    /// 大厅态（<c>Sync kind 4</c>）：同步发现应答的人数/对局状态（否则列表两列恒 0），
    /// 刷新状态行与 Start 可用性，Playing 时移交连接并切牌桌。
    /// </summary>
    /// <param name="payload">五字段大厅态。</param>
    private void OnLobbyChanged(LobbyStatePayload payload) =>
        PostToMainThread(() =>
        {
            if (_failed || _matchTaken || _leaving)
            {
                return;
            }

            _lastLobbyState = payload;
            _mode?.SetAdvertisement(payload.Players, payload.State == LobbyStates.Playing);
            _statusLine.Text = "大厅：" + StateText(payload.State)
                + "   人数：" + payload.Players.ToString() + "/" + payload.MaxPlayers.ToString()
                + "   准备位：" + payload.ReadyMask.ToString();
            int spectators = _mode?.Host.Spectators.Count ?? 0;
            _spectatorCountLabel.Text = "观战人数：" + spectators.ToString();
            bool allReady = AreAllNonHostPlayersReady(payload);
            _startButton.Disabled = payload.State != LobbyStates.Waiting || payload.Players < 1 || !allReady;
            _omniscientToggle.Disabled = payload.State != LobbyStates.Waiting;
            RefreshSeatSlots();

            if (payload.State == LobbyStates.Playing)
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

    /// <summary>根据最新大厅态与房主档案刷新四座槽位卡片。</summary>
    private void RefreshSeatSlots()
    {
        ClientSettingsData profile = ClientSettings.Current;
        int players = _lastLobbyState?.Players ?? (_joined ? 1 : 0);
        byte readyMask = _lastLobbyState?.ReadyMask ?? 0;
        byte settlingMask = _lastLobbyState?.SettlingMask ?? 0;
        byte hostSeat = _lastLobbyState?.HostSeat ?? HostSeat;

        for (int seat = 0; seat < _seatSlots.Length; seat++)
        {
            bool isSelf = seat == HostSeat;
            bool isHost = hostSeat == seat;
            bool isReady = (readyMask & (1 << seat)) != 0;
            bool isSettling = (settlingMask & (1 << seat)) != 0;
            SeatProfileEntry? remote = _lastSeatProfiles is { Length: 4 } ? _lastSeatProfiles[seat] : null;
            bool isHumanOccupied = remote is { Occupied: true, IsBot: false };
            bool occupied = (isSelf && _joined) || isHost || isReady || isHumanOccupied || seat < players;
            string name = isSelf
                ? profile.PlayerName
                : (isHumanOccupied && !string.IsNullOrWhiteSpace(remote!.Value.Name)
                    ? remote.Value.Name
                    : $"玩家 {seat + 1}");
            ushort avatarId = isSelf
                ? profile.AvatarId
                : (isHumanOccupied && remote!.Value.AvatarId is >= 1 and <= 18
                    ? remote.Value.AvatarId
                    : (ushort)((seat % 4) + 1));
            _seatSlots[seat].UpdateSlot(seat, occupied, name, avatarId, isHost, isReady, isSelf, isSettling);
        }
    }

    /// <summary>把连接移交给对局并切场景；本场景不再持有大厅（<see cref="_ExitTree"/> 因此不释放连接）。</summary>
    private void TakeMatch()
    {
        if (_matchTaken || _lobby is not { } lobby)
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
            Fail("移交对局失败：" + exception.Message);
            return;
        }

        _lobby = null;
        Error sceneError = GetTree().ChangeSceneToFile(LanGameScenePath);
        if (sceneError != Error.Ok)
        {
            Fail("切换对局场景失败：" + LanGameScenePath + "（" + sceneError.ToString() + "）");
        }
    }

    /// <summary>大厅状态文案；只上界面不上线。</summary>
    /// <param name="state">大厅状态字节。</param>
    /// <returns>中文状态名。</returns>
    private static string StateText(byte state) => state switch
    {
        LobbyStates.Waiting => "等待中",
        LobbyStates.Playing => "对局中",
        _ => "已关闭",
    };

    /// <summary>三态结果的中文文案，只上界面不上线。</summary>
    /// <param name="result">加入三态结果。</param>
    /// <returns>失败原因文案。</returns>
    private static string Describe(RoomJoinResult result) => result.Status switch
    {
        RoomJoinStatus.Rejected => "被拒绝（原因 " + result.RejectReason.ToString() + "）",
        RoomJoinStatus.Failed => string.IsNullOrWhiteSpace(result.FailureReason)
            ? "连接失败"
            : result.FailureReason,
        _ => "已加入",
    };

    /// <summary>失败出口：一行 stderr + <c>Quit(1)</c>，重复调用只生效一次。</summary>
    /// <param name="reason">人类可读原因；换行会被压成空格，保证只打一行。</param>
    private void Fail(string reason)
    {
        if (_failed || _leaving)
        {
            return;
        }

        _failed = true;
        _connectingOverlay.HideConnecting();
        string line = reason.Replace('\r', ' ').Replace('\n', ' ');
        _statusLine.Text = line;
        _startButton.Disabled = true;
        _omniscientToggle.Disabled = true;
        GD.PrintErr(FailurePrefix + line);
        GetTree().Quit(1);
    }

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
