using System.Globalization;
using Godot;
using Mahjong.Client.Audio;
using Mahjong.Client.View;
using Mahjong.Core.Content;
using Mahjong.Session.Replay;

namespace Mahjong.Client.UI;

/// <summary>
/// 本地回放选择器：扫描 <c>user://replays/</c> 与 <c>build/replays/</c> 下的 <c>*.mjr</c> 文件，
/// 按修改时间倒序展示文件名、时间、总帧数与兼容状态；不兼容条目置灰并显示原因，
/// 点击兼容条目直接进入 <c>ReplayPlayer.tscn</c>。
/// 列表展示经 <see cref="Populate"/> 接收独立的 <see cref="ReplayListItem"/>，供 M4 T-2 公网回放列表复用同一 UI 壳。
/// </summary>
public partial class LocalReplayPicker : Control
{
    private const string StartupScenePath = "res://Startup.tscn";
    private const string UserReplaysDir = "user://replays";

    private static readonly Color CompatibleTextColor = new(0.094f, 0.220f, 0.173f, 1f);
    private static readonly Color CompatibleMetaColor = new(0.298f, 0.478f, 0.412f, 1f);
    private static readonly Color CompatibleActionColor = new(0.106f, 0.478f, 0.345f, 1f);
    private static readonly Color IncompatibleTextColor = new(0.45f, 0.52f, 0.49f, 0.85f);
    private static readonly Color IncompatibleReasonColor = new(0.788f, 0.239f, 0.184f, 1f);

    private VBoxContainer _rows = null!;
    private Label _emptyHint = null!;
    private Label _statusLine = null!;
    private Button _refreshButton = null!;
    private Button _backButton = null!;
    private Button _settingsButton = null!;

    private StyleBoxFlat _rowNormalStyle = null!;
    private StyleBoxFlat _rowHoverStyle = null!;
    private StyleBoxFlat _rowDisabledStyle = null!;

    public override void _Ready()
    {
        UiFont.Apply(this);

        _rows = GetNode<VBoxContainer>("%Rows");
        _emptyHint = GetNode<Label>("%EmptyHint");
        _statusLine = GetNode<Label>("%StatusLine");
        _refreshButton = GetNode<Button>("%RefreshButton");
        _backButton = GetNode<Button>("%BackButton");
        _settingsButton = GetNode<Button>("%SettingsButton");

        InitRowStyles();

        _refreshButton.Pressed += OnRefreshPressed;
        _backButton.Pressed += OnBackPressed;
        _settingsButton.Pressed += OnSettingsPressed;

        AudioManager.Instance?.PlayBgm(BgmKind.MainMenu);
        RefreshList();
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
        IReadOnlyList<ReplayListItem> items;
        try
        {
            items = LocalReplayScanner.Scan(ResolveScanDirectories(), Startup.Content);
            _statusLine.Text = $"共扫描到 {items.Count} 份本地回放（user://replays 与 build/replays）";
        }
        catch (Exception exception)
        {
            items = Array.Empty<ReplayListItem>();
            _statusLine.Text = "扫描本地回放失败：" + exception.Message;
        }

        Populate(items);
    }

    /// <summary>用独立的 <see cref="ReplayListItem"/> 集合填充列表；兼容条目可点播放，不兼容条目置灰显示原因。</summary>
    public void Populate(IReadOnlyList<ReplayListItem> items)
    {
        ArgumentNullException.ThrowIfNull(items);

        foreach (Node child in _rows.GetChildren())
        {
            child.QueueFree();
        }

        _emptyHint.Visible = items.Count == 0;
        foreach (ReplayListItem item in items)
        {
            _rows.AddChild(BuildRow(item));
        }
    }

    private Control BuildRow(ReplayListItem item)
    {
        var button = new Button
        {
            CustomMinimumSize = new Vector2(0, 72),
            SizeFlagsHorizontal = SizeFlags.ExpandFill,
            FocusMode = FocusModeEnum.None,
            MouseDefaultCursorShape = item.IsCompatible ? CursorShape.PointingHand : CursorShape.Forbidden,
            Disabled = !item.IsCompatible,
            TooltipText = item.IsCompatible ? item.FilePath : (item.IncompatibilityReason ?? "不兼容"),
        };

        button.AddThemeStyleboxOverride("normal", item.IsCompatible ? _rowNormalStyle : _rowDisabledStyle);
        button.AddThemeStyleboxOverride("hover", item.IsCompatible ? _rowHoverStyle : _rowDisabledStyle);
        button.AddThemeStyleboxOverride("pressed", item.IsCompatible ? _rowHoverStyle : _rowDisabledStyle);
        button.AddThemeStyleboxOverride("disabled", _rowDisabledStyle);
        button.AddThemeStyleboxOverride("focus", new StyleBoxEmpty());

        var margin = new MarginContainer
        {
            MouseFilter = MouseFilterEnum.Ignore,
        };
        margin.SetAnchorsPreset(LayoutPreset.FullRect);
        margin.AddThemeConstantOverride("margin_left", 18);
        margin.AddThemeConstantOverride("margin_top", 10);
        margin.AddThemeConstantOverride("margin_right", 18);
        margin.AddThemeConstantOverride("margin_bottom", 10);
        button.AddChild(margin);

        var hbox = new HBoxContainer
        {
            MouseFilter = MouseFilterEnum.Ignore,
        };
        hbox.AddThemeConstantOverride("separation", 16);
        margin.AddChild(hbox);

        var left = new VBoxContainer
        {
            SizeFlagsHorizontal = SizeFlags.ExpandFill,
            SizeFlagsVertical = SizeFlags.ShrinkCenter,
            MouseFilter = MouseFilterEnum.Ignore,
        };
        left.AddThemeConstantOverride("separation", 4);
        hbox.AddChild(left);

        var nameLabel = new Label
        {
            Text = item.FileName,
            MouseFilter = MouseFilterEnum.Ignore,
            TextOverrunBehavior = TextServer.OverrunBehavior.TrimEllipsis,
        };
        nameLabel.AddThemeFontSizeOverride("font_size", 21);
        nameLabel.AddThemeColorOverride("font_color", item.IsCompatible ? CompatibleTextColor : IncompatibleTextColor);
        left.AddChild(nameLabel);

        string timeText = item.ModifiedAtUnixMs <= 0
            ? "时间未知"
            : DateTimeOffset.FromUnixTimeMilliseconds(item.ModifiedAtUnixMs)
                .ToLocalTime()
                .ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture);
        var timeLabel = new Label
        {
            Text = timeText,
            MouseFilter = MouseFilterEnum.Ignore,
        };
        timeLabel.AddThemeFontSizeOverride("font_size", 15);
        timeLabel.AddThemeColorOverride("font_color", item.IsCompatible ? CompatibleMetaColor : IncompatibleTextColor);
        left.AddChild(timeLabel);

        var right = new VBoxContainer
        {
            SizeFlagsVertical = SizeFlags.ShrinkCenter,
            MouseFilter = MouseFilterEnum.Ignore,
        };
        right.AddThemeConstantOverride("separation", 4);
        hbox.AddChild(right);

        var statusLabel = new Label
        {
            Text = item.IsCompatible ? item.StatusText : "不兼容",
            HorizontalAlignment = HorizontalAlignment.Right,
            MouseFilter = MouseFilterEnum.Ignore,
        };
        statusLabel.AddThemeFontSizeOverride("font_size", 18);
        statusLabel.AddThemeColorOverride("font_color", item.IsCompatible ? CompatibleMetaColor : IncompatibleReasonColor);
        right.AddChild(statusLabel);

        var detailLabel = new Label
        {
            Text = item.IsCompatible ? "点击播放 ▶" : (item.IncompatibilityReason ?? "无法播放"),
            HorizontalAlignment = HorizontalAlignment.Right,
            MouseFilter = MouseFilterEnum.Ignore,
        };
        detailLabel.AddThemeFontSizeOverride("font_size", 15);
        detailLabel.AddThemeColorOverride("font_color", item.IsCompatible ? CompatibleActionColor : IncompatibleReasonColor);
        right.AddChild(detailLabel);

        if (item.IsCompatible)
        {
            string targetPath = item.FilePath;
            button.Pressed += () => OpenReplay(targetPath);
        }

        return button;
    }

    private void OpenReplay(string filePath)
    {
        AudioManager.Instance?.PlaySfx(SfxKind.Button);
        Startup.SetReplayFilePath(filePath);
        Startup.ReplayFromPicker = true;
        Error error = GetTree().ChangeSceneToFile(Startup.ReplayScenePath);
        if (error != Error.Ok)
        {
            Startup.ReplayFromPicker = false;
            _statusLine.Text = $"打开回放失败：{error}";
        }
    }

    private void OnRefreshPressed()
    {
        AudioManager.Instance?.PlaySfx(SfxKind.Button);
        RefreshList();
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

    private void OnSettingsPressed()
    {
        AudioManager.Instance?.PlaySfx(SfxKind.Button);
        SettingsDialog.Open(this);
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

    private void InitRowStyles()
    {
        _rowNormalStyle = MakeRowStyle(
            Colors.White,
            new Color(0.796f, 0.898f, 0.855f, 1f));
        _rowHoverStyle = MakeRowStyle(
            new Color(0.941f, 0.988f, 0.976f, 1f),
            new Color(0.400f, 0.890f, 0.933f, 1f));
        _rowDisabledStyle = MakeRowStyle(
            new Color(0.945f, 0.960f, 0.953f, 0.85f),
            new Color(0.830f, 0.875f, 0.855f, 0.8f));
    }

    private static StyleBoxFlat MakeRowStyle(Color bg, Color border) => new()
    {
        BgColor = bg,
        BorderColor = border,
        BorderWidthLeft = 1,
        BorderWidthTop = 1,
        BorderWidthRight = 1,
        BorderWidthBottom = 1,
        CornerRadiusTopLeft = 12,
        CornerRadiusTopRight = 12,
        CornerRadiusBottomRight = 12,
        CornerRadiusBottomLeft = 12,
    };
}
