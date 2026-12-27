using System.Globalization;
using Godot;
using Mahjong.Client.Audio;
using Mahjong.Client.Network;
using Mahjong.Client.Settings;
using Mahjong.Client.View;
using Mahjong.Core.Content;
using Mahjong.Session.Network;
using Mahjong.Session.Replay;

namespace Mahjong.Client.UI;

/// <summary>
/// 统一双 Tab 回放浏览器（M4 T-2）：
/// - 「本地回放」扫描 <c>user://replays/</c> 与 <c>build/replays/</c>，支持按模式（全部/单机/局域网/公网）筛选、
///   四家玩家与总分展示、确认删除，以及不兼容条目置灰保留元数据。
/// - 「服务器回放」拉取最近 30 局公网回放，支持房间码筛选、`.part` + Range 断点续传下载、已缓存直播与删缓存。
/// </summary>
public partial class LocalReplayPicker : Control
{
    private const string StartupScenePath = "res://Startup.tscn";
    private const string UserReplaysDir = "user://replays";

    private static readonly Color Emerald = new(0.106f, 0.478f, 0.345f, 1f);
    private static readonly Color EmeraldDark = new(0.067f, 0.420f, 0.294f, 1f);
    private static readonly Color EmeraldLight = new(0.145f, 0.569f, 0.416f, 1f);
    private static readonly Color IceCyan = new(0.400f, 0.890f, 0.933f, 0.95f);
    private static readonly Color InactiveBg = new(0.937f, 0.969f, 0.953f, 1f);
    private static readonly Color InactiveBorder = new(0.816f, 0.902f, 0.863f, 1f);
    private static readonly Color InactiveText = new(0.208f, 0.388f, 0.322f, 1f);
    private static readonly Color CompatibleTextColor = new(0.094f, 0.220f, 0.173f, 1f);
    private static readonly Color CompatibleMetaColor = new(0.298f, 0.478f, 0.412f, 1f);
    private static readonly Color IncompatibleTextColor = new(0.45f, 0.52f, 0.49f, 0.85f);
    private static readonly Color IncompatibleReasonColor = new(0.788f, 0.239f, 0.184f, 1f);

    private static readonly Color SingleBadgeBg = new(0.87f, 0.95f, 0.91f, 1f);
    private static readonly Color SingleBadgeText = new(0.09f, 0.42f, 0.30f, 1f);
    private static readonly Color LanBadgeBg = new(0.86f, 0.93f, 0.99f, 1f);
    private static readonly Color LanBadgeText = new(0.10f, 0.36f, 0.66f, 1f);
    private static readonly Color OnlineBadgeBg = new(0.99f, 0.93f, 0.82f, 1f);
    private static readonly Color OnlineBadgeText = new(0.68f, 0.38f, 0.05f, 1f);
    private static readonly Color UnknownBadgeBg = new(0.92f, 0.94f, 0.93f, 1f);
    private static readonly Color UnknownBadgeText = new(0.36f, 0.44f, 0.41f, 1f);

    private readonly CancellationTokenSource _lifetimeCts = new();
    private IReadOnlyList<ReplayListItem> _allLocalItems = Array.Empty<ReplayListItem>();
    private ReplayMode? _localModeFilter;
    private bool _onServerTab;
    private string _serverUrl = string.Empty;
    private string _serverRoomFilter = string.Empty;
    private bool _busy;

    private Button _localTabButton = null!;
    private Button _serverTabButton = null!;
    private Button _refreshButton = null!;
    private Button _backButton = null!;
    private Control _localToolbar = null!;
    private Control _serverToolbar = null!;
    private Button _filterAll = null!;
    private Button _filterSingle = null!;
    private Button _filterLan = null!;
    private Button _filterOnline = null!;
    private LineEdit _serverFilterInput = null!;
    private Button _serverFilterButton = null!;
    private Button _serverClearFilterButton = null!;
    private Label _serverUrlHint = null!;
    private VBoxContainer _rows = null!;
    private Label _emptyHint = null!;
    private Label _statusLine = null!;
    private ConnectingOverlay _connectingOverlay = null!;

    public override void _Ready()
    {
        UiFont.Apply(this);

        _localTabButton = GetNode<Button>("%LocalTabButton");
        _serverTabButton = GetNode<Button>("%ServerTabButton");
        _refreshButton = GetNode<Button>("%RefreshButton");
        _backButton = GetNode<Button>("%BackButton");
        _localToolbar = GetNode<Control>("%LocalToolbar");
        _serverToolbar = GetNode<Control>("%ServerToolbar");
        _filterAll = GetNode<Button>("%FilterAll");
        _filterSingle = GetNode<Button>("%FilterSingle");
        _filterLan = GetNode<Button>("%FilterLan");
        _filterOnline = GetNode<Button>("%FilterOnline");
        _serverFilterInput = GetNode<LineEdit>("%ServerFilterInput");
        _serverFilterButton = GetNode<Button>("%ServerFilterButton");
        _serverClearFilterButton = GetNode<Button>("%ServerClearFilterButton");
        _serverUrlHint = GetNode<Label>("%ServerUrlHint");
        _rows = GetNode<VBoxContainer>("%Rows");
        _emptyHint = GetNode<Label>("%EmptyHint");
        _statusLine = GetNode<Label>("%StatusLine");
        _connectingOverlay = GetNode<ConnectingOverlay>("%ConnectingOverlay");

        _serverUrl = ClientSettings.Current.PublicServerUrl;
        _serverUrlHint.Text = string.IsNullOrEmpty(_serverUrl) ? "未配置服务器" : _serverUrl;

        StyleTabButton(_refreshButton, active: false, padH: 14, padV: 6, radius: 8);
        StyleTabButton(_serverFilterButton, active: true, padH: 14, padV: 5, radius: 8);
        StyleTabButton(_serverClearFilterButton, active: false, padH: 14, padV: 5, radius: 8);

        _backButton.Pressed += OnBackPressed;
        _localTabButton.Pressed += () => SwitchTab(serverTab: false);
        _serverTabButton.Pressed += () => SwitchTab(serverTab: true);
        _refreshButton.Pressed += OnRefreshPressed;

        _filterAll.Pressed += () => SetLocalFilter(null);
        _filterSingle.Pressed += () => SetLocalFilter(ReplayMode.SinglePlayer);
        _filterLan.Pressed += () => SetLocalFilter(ReplayMode.Lan);
        _filterOnline.Pressed += () => SetLocalFilter(ReplayMode.Online);

        _serverFilterButton.Pressed += OnApplyServerFilter;
        _serverClearFilterButton.Pressed += OnClearServerFilter;
        _serverFilterInput.TextSubmitted += _ => OnApplyServerFilter();

        AudioManager.Instance?.PlayBgm(BgmKind.MainMenu);
        UpdateFilterButtonStyles();
        SwitchTab(serverTab: false);
    }

    public override void _ExitTree()
    {
        _lifetimeCts.Cancel();
        _lifetimeCts.Dispose();
    }

    public override void _UnhandledInput(InputEvent @event)
    {
        if (@event.IsActionPressed("ui_cancel"))
        {
            GetViewport().SetInputAsHandled();
            OnBackPressed();
        }
    }

    /// <summary>重新扫描本地回放目录并刷新列表。</summary>
    public void RefreshList()
    {
        try
        {
            _allLocalItems = LocalReplayScanner.Scan(ResolveScanDirectories(), Startup.Content);
        }
        catch (Exception exception)
        {
            _allLocalItems = Array.Empty<ReplayListItem>();
            _statusLine.Text = "扫描本地回放失败：" + exception.Message;
            Populate(_allLocalItems);
            return;
        }

        ApplyLocalFilter();
    }

    /// <summary>用独立的 <see cref="ReplayListItem"/> 集合填充列表；兼容条目可点播放，不兼容条目置灰保留元数据。</summary>
    public void Populate(IReadOnlyList<ReplayListItem> items)
    {
        ArgumentNullException.ThrowIfNull(items);

        ClearChildren(_rows);
        _emptyHint.Text = _localModeFilter is null
            ? "未找到本地回放文件（对局完整结束后会自动保存到 user://replays/）"
            : $"暂无「{ModeDisplayName(_localModeFilter.Value)}」模式的本地回放";
        _emptyHint.Visible = items.Count == 0;
        foreach (ReplayListItem item in items)
        {
            _rows.AddChild(BuildLocalRow(item));
        }
    }

    private void SwitchTab(bool serverTab)
    {
        _onServerTab = serverTab;
        _localToolbar.Visible = !serverTab;
        _serverToolbar.Visible = serverTab;
        StyleTabButton(_localTabButton, active: !serverTab, padH: 16, padV: 6, radius: 10);
        StyleTabButton(_serverTabButton, active: serverTab, padH: 16, padV: 6, radius: 10);

        if (serverTab)
        {
            _ = RefreshServerListAsync();
        }
        else
        {
            RefreshList();
        }
    }

    private void OnRefreshPressed()
    {
        AudioManager.Instance?.PlaySfx(SfxKind.Button);
        if (_onServerTab)
        {
            _ = RefreshServerListAsync();
        }
        else
        {
            RefreshList();
        }
    }

    private void SetLocalFilter(ReplayMode? mode)
    {
        AudioManager.Instance?.PlaySfx(SfxKind.Button);
        _localModeFilter = mode;
        UpdateFilterButtonStyles();
        ApplyLocalFilter();
    }

    private void UpdateFilterButtonStyles()
    {
        StyleTabButton(_filterAll, _localModeFilter is null, padH: 12, padV: 4, radius: 8);
        StyleTabButton(_filterSingle, _localModeFilter == ReplayMode.SinglePlayer, padH: 12, padV: 4, radius: 8);
        StyleTabButton(_filterLan, _localModeFilter == ReplayMode.Lan, padH: 12, padV: 4, radius: 8);
        StyleTabButton(_filterOnline, _localModeFilter == ReplayMode.Online, padH: 12, padV: 4, radius: 8);
    }

    private void ApplyLocalFilter()
    {
        IReadOnlyList<ReplayListItem> filtered = _localModeFilter is null
            ? _allLocalItems
            : _allLocalItems.Where(item => item.Mode == _localModeFilter.Value).ToArray();
        _statusLine.Text = _localModeFilter is null
            ? $"本地共 {filtered.Count} 份回放"
            : $"{ModeDisplayName(_localModeFilter.Value)}：{filtered.Count} / {_allLocalItems.Count} 份回放";
        Populate(filtered);
    }

    private void OnApplyServerFilter()
    {
        AudioManager.Instance?.PlaySfx(SfxKind.Button);
        string raw = RoomCodeGenerator.Normalize(_serverFilterInput.Text);
        if (raw.Length > 0 && !RoomCodeGenerator.IsValid(raw))
        {
            _statusLine.Text = "请输入合法的 6 位房间码（不含 0/O/1/I），或留空显示全部。";
            return;
        }

        _serverRoomFilter = raw;
        _serverClearFilterButton.Visible = raw.Length > 0;
        _ = RefreshServerListAsync();
    }

    private void OnClearServerFilter()
    {
        AudioManager.Instance?.PlaySfx(SfxKind.Button);
        _serverFilterInput.Text = string.Empty;
        _serverRoomFilter = string.Empty;
        _serverClearFilterButton.Visible = false;
        _ = RefreshServerListAsync();
    }

    private async Task RefreshServerListAsync()
    {
        if (string.IsNullOrEmpty(_serverUrl))
        {
            ClearChildren(_rows);
            _emptyHint.Text = "尚未配置公网服务器，请返回主界面点击左上角头像设置服务器地址。";
            _emptyHint.Visible = true;
            _statusLine.Text = "服务器未配置";
            return;
        }

        _emptyHint.Visible = false;
        _statusLine.Text = "正在拉取服务器最近 30 局回放…";
        PublicApiResult<PublicReplayListItemDto[]> res = await PublicServerClient
            .ListReplaysAsync(_serverUrl, _serverRoomFilter, 30, _lifetimeCts.Token)
            .ConfigureAwait(false);
        Post(() =>
        {
            if (!_onServerTab)
            {
                return;
            }

            ClearChildren(_rows);
            if (!res.Succeeded || res.Data is null)
            {
                _emptyHint.Text = res.Error ?? "无法加载服务器回放，请检查网络后刷新。";
                _emptyHint.Visible = true;
                _statusLine.Text = "加载服务器回放失败";
                return;
            }

            _emptyHint.Text = string.IsNullOrEmpty(_serverRoomFilter)
                ? "服务器暂无回放记录"
                : $"未找到房间 {_serverRoomFilter} 的回放记录";
            _emptyHint.Visible = res.Data.Length == 0;
            _statusLine.Text = $"服务器共 {res.Data.Length} 局回放（最近 30 局）";

            string cacheDir = ProjectSettings.GlobalizePath(UserReplaysDir);
            foreach (PublicReplayListItemDto item in res.Data)
            {
                _rows.AddChild(BuildServerRow(item, cacheDir));
            }
        });
    }

    private Control BuildLocalRow(ReplayListItem item)
    {
        var card = new PanelContainer();
        card.AddThemeStyleboxOverride("panel", MakeRowCardStyle(item.IsCompatible));

        var hbox = new HBoxContainer();
        hbox.AddThemeConstantOverride("separation", 12);
        card.AddChild(hbox);

        var info = new VBoxContainer
        {
            SizeFlagsHorizontal = SizeFlags.ExpandFill,
            SizeFlagsVertical = SizeFlags.ShrinkCenter,
        };
        info.AddThemeConstantOverride("separation", 4);
        hbox.AddChild(info);

        var topLine = new HBoxContainer();
        topLine.AddThemeConstantOverride("separation", 8);
        info.AddChild(topLine);

        topLine.AddChild(BuildModeBadge(item.Mode, item.RoomCode));

        long timestamp = item.CreatedAtUnixMs > 0 ? item.CreatedAtUnixMs : item.ModifiedAtUnixMs;
        string timeText = timestamp <= 0
            ? "时间未知"
            : DateTimeOffset.FromUnixTimeMilliseconds(timestamp)
                .ToLocalTime()
                .ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture);
        var timeLabel = new Label
        {
            Text = item.IsCompatible ? $"{timeText} · {item.StatusText}" : $"{timeText} · {item.StatusText}",
            SizeFlagsVertical = SizeFlags.ShrinkCenter,
        };
        timeLabel.AddThemeFontSizeOverride("font_size", 17);
        timeLabel.AddThemeColorOverride("font_color", item.IsCompatible ? CompatibleTextColor : IncompatibleTextColor);
        topLine.AddChild(timeLabel);

        if (!item.IsCompatible && !string.IsNullOrWhiteSpace(item.IncompatibilityReason))
        {
            var reasonLabel = new Label
            {
                Text = item.IncompatibilityReason,
                SizeFlagsVertical = SizeFlags.ShrinkCenter,
            };
            reasonLabel.AddThemeFontSizeOverride("font_size", 15);
            reasonLabel.AddThemeColorOverride("font_color", IncompatibleReasonColor);
            topLine.AddChild(reasonLabel);
        }

        string playersLine = FormatPlayersAndScores(item.PlayerNames, item.TotalScores, item.FileName);
        var subLabel = new Label
        {
            Text = playersLine,
            TextOverrunBehavior = TextServer.OverrunBehavior.TrimEllipsis,
        };
        subLabel.AddThemeFontSizeOverride("font_size", 15);
        subLabel.AddThemeColorOverride("font_color", item.IsCompatible ? CompatibleMetaColor : IncompatibleTextColor);
        info.AddChild(subLabel);

        var actions = new HBoxContainer
        {
            SizeFlagsVertical = SizeFlags.ShrinkCenter,
        };
        actions.AddThemeConstantOverride("separation", 8);
        hbox.AddChild(actions);

        string targetPath = item.FilePath;
        var playBtn = new Button
        {
            Text = "播放",
            CustomMinimumSize = new Vector2(82, 38),
            Disabled = !item.IsCompatible,
            FocusMode = FocusModeEnum.None,
            MouseDefaultCursorShape = item.IsCompatible ? CursorShape.PointingHand : CursorShape.Forbidden,
        };
        StyleTabButton(playBtn, active: item.IsCompatible, padH: 14, padV: 5, radius: 8);
        if (item.IsCompatible)
        {
            playBtn.Pressed += () => OpenReplay(targetPath);
        }

        actions.AddChild(playBtn);

        var deleteBtn = new Button
        {
            Text = "删除",
            CustomMinimumSize = new Vector2(72, 38),
            FocusMode = FocusModeEnum.None,
            MouseDefaultCursorShape = CursorShape.PointingHand,
        };
        StyleDangerButton(deleteBtn, padH: 12, padV: 5, radius: 8);
        string displayName = item.FileName;
        deleteBtn.Pressed += () => ConfirmDeleteFile(targetPath, $"确定删除本地回放「{displayName}」吗？");
        actions.AddChild(deleteBtn);

        return card;
    }

    private Control BuildServerRow(PublicReplayListItemDto item, string cacheDir)
    {
        string? cachedPath = PublicServerClient.TryFindCachedReplay(cacheDir, item.Id);
        bool isCached = cachedPath is not null;

        var card = new PanelContainer();
        card.AddThemeStyleboxOverride("panel", MakeRowCardStyle(compatible: true));

        var hbox = new HBoxContainer();
        hbox.AddThemeConstantOverride("separation", 12);
        card.AddChild(hbox);

        var info = new VBoxContainer
        {
            SizeFlagsHorizontal = SizeFlags.ExpandFill,
            SizeFlagsVertical = SizeFlags.ShrinkCenter,
        };
        info.AddThemeConstantOverride("separation", 4);
        hbox.AddChild(info);

        var topLine = new HBoxContainer();
        topLine.AddThemeConstantOverride("separation", 8);
        info.AddChild(topLine);

        topLine.AddChild(BuildModeBadge(ReplayMode.Online, item.RoomCode));

        string state = item.Completed ? "完整" : "未完成";
        string time = item.CreatedAt.ToLocalTime().ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture);
        string cacheTag = isCached ? " · 已缓存" : string.Empty;
        var titleLabel = new Label
        {
            Text = $"{time} · {state} · {item.Size / 1024.0:F1} KB{cacheTag}",
            SizeFlagsVertical = SizeFlags.ShrinkCenter,
        };
        titleLabel.AddThemeFontSizeOverride("font_size", 17);
        titleLabel.AddThemeColorOverride("font_color", CompatibleTextColor);
        topLine.AddChild(titleLabel);

        var playersLabel = new Label
        {
            Text = "玩家：" + string.Join(" / ", item.Players),
            TextOverrunBehavior = TextServer.OverrunBehavior.TrimEllipsis,
        };
        playersLabel.AddThemeFontSizeOverride("font_size", 15);
        playersLabel.AddThemeColorOverride("font_color", CompatibleMetaColor);
        info.AddChild(playersLabel);

        var actions = new HBoxContainer
        {
            SizeFlagsVertical = SizeFlags.ShrinkCenter,
        };
        actions.AddThemeConstantOverride("separation", 8);
        hbox.AddChild(actions);

        string id = item.Id;
        string roomCode = item.RoomCode;
        var primaryBtn = new Button
        {
            Text = isCached ? "播放" : "下载并播放",
            CustomMinimumSize = new Vector2(isCached ? 82 : 122, 38),
            FocusMode = FocusModeEnum.None,
            MouseDefaultCursorShape = CursorShape.PointingHand,
        };
        StyleTabButton(primaryBtn, active: true, padH: 14, padV: 5, radius: 8);
        primaryBtn.Pressed += () =>
        {
            if (isCached && cachedPath is not null)
            {
                OpenReplay(cachedPath);
            }
            else
            {
                BeginDownloadAndPlay(id, roomCode);
            }
        };
        actions.AddChild(primaryBtn);

        if (isCached && cachedPath is not null)
        {
            string localPath = cachedPath;
            var removeCacheBtn = new Button
            {
                Text = "删缓存",
                CustomMinimumSize = new Vector2(78, 38),
                FocusMode = FocusModeEnum.None,
                MouseDefaultCursorShape = CursorShape.PointingHand,
            };
            StyleDangerButton(removeCacheBtn, padH: 10, padV: 5, radius: 8);
            removeCacheBtn.Pressed += () => ConfirmDeleteFile(localPath, $"确定删除房间 {roomCode} 的本地回放缓存吗？删除后仍可重新下载。");
            actions.AddChild(removeCacheBtn);
        }

        return card;
    }

    private void BeginDownloadAndPlay(string replayId, string roomCode)
    {
        if (_busy || string.IsNullOrEmpty(_serverUrl))
        {
            return;
        }

        AudioManager.Instance?.PlaySfx(SfxKind.Button);
        _busy = true;
        _connectingOverlay.ShowConnecting("正在下载回放…");
        string replayDir = ProjectSettings.GlobalizePath(UserReplaysDir);

        _ = Task.Run(async () =>
        {
            PublicApiResult<string> res = await PublicServerClient
                .DownloadReplayAsync(_serverUrl, replayId, replayDir, _lifetimeCts.Token, roomCode: roomCode)
                .ConfigureAwait(false);
            Post(() =>
            {
                _busy = false;
                _connectingOverlay.HideConnecting();
                if (!res.Succeeded || string.IsNullOrEmpty(res.Data))
                {
                    _statusLine.Text = res.Error ?? "下载回放失败。";
                    return;
                }

                OpenReplay(res.Data);
            });
        });
    }

    private void ConfirmDeleteFile(string filePath, string message)
    {
        AudioManager.Instance?.PlaySfx(SfxKind.Button);
        ConfirmDialog.Open(
            this,
            "删除回放",
            message,
            "删除",
            "取消",
            () =>
            {
                if (!PublicServerClient.DeleteLocalReplay(filePath))
                {
                    _statusLine.Text = "删除失败，请检查文件是否被占用。";
                    return;
                }

                if (_onServerTab)
                {
                    _ = RefreshServerListAsync();
                }
                else
                {
                    RefreshList();
                }
            });
    }

    private void OpenReplay(string filePath)
    {
        AudioManager.Instance?.PlaySfx(SfxKind.Button);
        Startup.SetReplayFilePath(filePath);
        Startup.ReplayFromPicker = true;
        Startup.ReturnToPublicRoom = false;
        Error error = GetTree().ChangeSceneToFile(Startup.ReplayScenePath);
        if (error != Error.Ok)
        {
            Startup.ReplayFromPicker = false;
            _statusLine.Text = $"打开回放失败：{error}";
        }
    }

    private void OnBackPressed()
    {
        AudioManager.Instance?.PlaySfx(SfxKind.Button);
        Error error = GetTree().ChangeSceneToFile(StartupScenePath);
        if (error != Error.Ok)
        {
            _statusLine.Text = $"返回主界面失败：{error}";
        }
    }

    private static Control BuildModeBadge(ReplayMode mode, string? roomCode)
    {
        (Color bg, Color fg) = mode switch
        {
            ReplayMode.SinglePlayer => (SingleBadgeBg, SingleBadgeText),
            ReplayMode.Lan => (LanBadgeBg, LanBadgeText),
            ReplayMode.Online => (OnlineBadgeBg, OnlineBadgeText),
            _ => (UnknownBadgeBg, UnknownBadgeText),
        };

        string labelText = string.IsNullOrWhiteSpace(roomCode)
            ? ModeDisplayName(mode)
            : $"{ModeDisplayName(mode)} · {roomCode}";

        var pill = new PanelContainer
        {
            SizeFlagsVertical = SizeFlags.ShrinkCenter,
        };
        var style = new StyleBoxFlat
        {
            BgColor = bg,
            ContentMarginLeft = 8,
            ContentMarginRight = 8,
            ContentMarginTop = 2,
            ContentMarginBottom = 2,
            CornerDetail = 6,
        };
        style.SetCornerRadiusAll(6);
        pill.AddThemeStyleboxOverride("panel", style);

        var label = new Label
        {
            Text = labelText,
        };
        label.AddThemeFontSizeOverride("font_size", 14);
        label.AddThemeColorOverride("font_color", fg);
        pill.AddChild(label);
        return pill;
    }

    private static string ModeDisplayName(ReplayMode mode) => mode switch
    {
        ReplayMode.SinglePlayer => "单机",
        ReplayMode.Lan => "局域网",
        ReplayMode.Online => "公网",
        _ => "本地",
    };

    private static string FormatPlayersAndScores(
        IReadOnlyList<string>? names,
        IReadOnlyList<int>? totalScores,
        string fallbackFileName)
    {
        if (names is null || names.Count == 0)
        {
            return fallbackFileName;
        }

        string[] parts = new string[names.Count];
        for (int index = 0; index < names.Count; index++)
        {
            if (totalScores is not null && index < totalScores.Count)
            {
                int score = totalScores[index];
                string sign = score >= 0 ? "+" : string.Empty;
                parts[index] = $"{names[index]} {sign}{score}";
            }
            else
            {
                parts[index] = names[index];
            }
        }

        return string.Join(" / ", parts);
    }

    private static IReadOnlyList<string> ResolveScanDirectories()
    {
        var dirs = new List<string>
        {
            ProjectSettings.GlobalizePath(UserReplaysDir),
            Path.Combine(Directory.GetCurrentDirectory(), "build", "replays"),
        };

        try
        {
            string contentDir = ClientContentPaths.Resolve();
            string? repoRoot = Directory.GetParent(contentDir)?.FullName;
            if (!string.IsNullOrWhiteSpace(repoRoot))
            {
                dirs.Add(Path.Combine(repoRoot, "build", "replays"));
            }
        }
        catch (Exception)
        {
            // 内容路径解析失败时保留前两个默认目录。
        }

        return dirs;
    }

    private static StyleBoxFlat MakeRowCardStyle(bool compatible)
    {
        var box = new StyleBoxFlat
        {
            BgColor = compatible ? Colors.White : new Color(0.945f, 0.960f, 0.953f, 0.88f),
            BorderColor = compatible ? new Color(0.796f, 0.898f, 0.855f, 1f) : new Color(0.830f, 0.875f, 0.855f, 0.85f),
            ContentMarginLeft = 16,
            ContentMarginRight = 16,
            ContentMarginTop = 10,
            ContentMarginBottom = 10,
            CornerDetail = 8,
        };
        box.SetBorderWidthAll(1);
        box.SetCornerRadiusAll(12);
        return box;
    }

    private static void StyleTabButton(Button button, bool active, int padH, int padV, int radius)
    {
        StyleBoxFlat Make(Color bg, Color border)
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
            box.SetBorderWidthAll(1);
            box.SetCornerRadiusAll(radius);
            return box;
        }

        button.AddThemeStyleboxOverride("normal", Make(active ? Emerald : InactiveBg, active ? EmeraldDark : InactiveBorder));
        button.AddThemeStyleboxOverride("hover", Make(active ? EmeraldLight : new Color(0.878f, 0.945f, 0.922f, 1f), IceCyan));
        button.AddThemeStyleboxOverride("pressed", Make(active ? EmeraldDark : new Color(0.820f, 0.910f, 0.875f, 1f), EmeraldDark));
        button.AddThemeStyleboxOverride("disabled", Make(InactiveBg, InactiveBorder));
        button.AddThemeStyleboxOverride("focus", new StyleBoxEmpty());

        Color text = active ? Colors.White : InactiveText;
        button.AddThemeColorOverride("font_color", text);
        button.AddThemeColorOverride("font_hover_color", active ? Colors.White : EmeraldDark);
        button.AddThemeColorOverride("font_pressed_color", text);
        button.AddThemeColorOverride("font_disabled_color", new Color(0.45f, 0.54f, 0.51f, 0.85f));
    }

    private static void StyleDangerButton(Button button, int padH, int padV, int radius)
    {
        StyleBoxFlat Make(Color bg, Color border)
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
            box.SetBorderWidthAll(1);
            box.SetCornerRadiusAll(radius);
            return box;
        }

        button.AddThemeStyleboxOverride("normal", Make(new Color(0.99f, 0.94f, 0.94f, 1f), new Color(0.90f, 0.72f, 0.70f, 1f)));
        button.AddThemeStyleboxOverride("hover", Make(new Color(0.98f, 0.86f, 0.85f, 1f), IncompatibleReasonColor));
        button.AddThemeStyleboxOverride("pressed", Make(new Color(0.95f, 0.78f, 0.76f, 1f), IncompatibleReasonColor));
        button.AddThemeStyleboxOverride("focus", new StyleBoxEmpty());

        button.AddThemeColorOverride("font_color", IncompatibleReasonColor);
        button.AddThemeColorOverride("font_hover_color", new Color(0.65f, 0.14f, 0.10f, 1f));
        button.AddThemeColorOverride("font_pressed_color", new Color(0.60f, 0.12f, 0.08f, 1f));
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
