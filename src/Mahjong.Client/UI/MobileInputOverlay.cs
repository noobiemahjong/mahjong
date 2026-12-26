using Godot;
using Mahjong.Client.View;

namespace Mahjong.Client.UI;

/// <summary>
/// 移动端全局悬浮输入条（Autoload）：在 <see cref="_Process"/> 中轮询 <see cref="Viewport.GuiGetFocusOwner"/>，
/// 接管所有可编辑业务 <see cref="LineEdit"/>，在软键盘上方（高度未知或越界时兜底停靠顶部安全区下方）
/// 弹出悬浮输入条，避免输入法遮挡输入框及在 <c>gui_focus_changed</c> 回调内同步抢焦点引发重入崩溃。
/// 默认仅移动端启用；桌面端可通过命令行参数 <see cref="MobileInputArg"/> 强制开启预览。
/// 关闭时统一按「确认保留」处理：写回目标文本并触发 <see cref="LineEdit.SignalName.TextSubmitted"/>。
/// </summary>
public partial class MobileInputOverlay : CanvasLayer
{
    /// <summary>目标 <see cref="LineEdit"/> 上用于指定常驻字段标题的元数据键。</summary>
    public const string InputLabelMetaKey = "input_label";

    /// <summary>桌面端强制启用悬浮输入条的命令行参数。</summary>
    public const string MobileInputArg = "--mobile-input";

    private const int OverlayLayer = 200;
    private const float HorizontalPadding = 20f;
    private const float TopSafePadding = 12f;
    private const float KeyboardGap = 8f;
    private const float MinBarWidth = 320f;
    private const float MinBarHeight = 84f;
    private const double TopFallbackWaitSeconds = 1.0;
    private const double ResidualSettleSeconds = 0.35;
    private const double KeyboardHideDebounceSeconds = 0.12;
    private const int MinKeyboardPxFloor = 60;

    private Viewport? _viewport;
    private Control _root = null!;
    private ColorRect _dimmer = null!;
    private PanelContainer _bar = null!;
    private Label _fieldLabel = null!;
    private LineEdit _proxyInput = null!;
    private Button _toggleSecretButton = null!;
    private Button _doneButton = null!;

    private LineEdit? _target;
    private bool _enabled;
    private bool _isOpen;
    private bool _sawKeyboardVisible;
    private bool _barShown;
    private bool _clearedResidualKb;
    private int _prevKbPx;
    private int _peakKbPx;
    private double _openElapsed;
    private double _hiddenKbElapsed;

    public override void _Ready()
    {
        Layer = OverlayLayer;
        _enabled = ShouldEnable();
        if (!_enabled)
        {
            SetProcess(false);
            SetProcessUnhandledInput(false);
            return;
        }

        BuildUi();

        _viewport = GetViewport();
        if (_viewport is not null)
        {
            _viewport.SizeChanged += OnViewportSizeChanged;
        }
    }

    public override void _ExitTree()
    {
        if (_viewport is not null && GodotObject.IsInstanceValid(_viewport))
        {
            _viewport.SizeChanged -= OnViewportSizeChanged;
        }

        _viewport = null;
        _target = null;
    }

    public override void _Process(double delta)
    {
        if (!_enabled)
        {
            return;
        }

        try
        {
            if (!_isOpen)
            {
                if (_viewport is null || !GodotObject.IsInstanceValid(_viewport))
                {
                    return;
                }

                Control? focused = _viewport.GuiGetFocusOwner();
                if (focused is LineEdit target
                    && !ReferenceEquals(target, _proxyInput)
                    && target.Editable
                    && target.IsVisibleInTree())
                {
                    OpenFor(target);
                }

                return;
            }

            if (_target is null || !GodotObject.IsInstanceValid(_target) || !_target.IsVisibleInTree())
            {
                CommitAndClose();
                return;
            }

            _openElapsed += delta;
            int kbPx = DisplayServer.VirtualKeyboardGetHeight();
            int minKbPx = GetMinKeyboardPx();
            bool isRising = kbPx > _prevKbPx;
            if (kbPx < minKbPx)
            {
                _clearedResidualKb = true;
            }

            bool isCollapsed = _sawKeyboardVisible && _peakKbPx > 0 && kbPx <= (int)(_peakKbPx * 0.35f);
            if (kbPx >= minKbPx && !isCollapsed)
            {
                if (_clearedResidualKb || isRising || _openElapsed >= ResidualSettleSeconds)
                {
                    _sawKeyboardVisible = true;
                }

                if (_sawKeyboardVisible)
                {
                    _peakKbPx = Math.Max(_peakKbPx, kbPx);
                    if (!_barShown)
                    {
                        _barShown = true;
                        _bar.Visible = true;
                    }

                    _hiddenKbElapsed = 0.0;
                    UpdateBarLayout(kbPx);
                }
            }
            else if (_sawKeyboardVisible)
            {
                _hiddenKbElapsed += delta;
                if (_hiddenKbElapsed >= KeyboardHideDebounceSeconds)
                {
                    CommitAndClose();
                    return;
                }
            }
            else if (_openElapsed >= TopFallbackWaitSeconds)
            {
                if (!_barShown)
                {
                    _barShown = true;
                    _bar.Visible = true;
                }

                UpdateBarLayout(0);
            }

            _prevKbPx = kbPx;
            if (_sawKeyboardVisible && !_proxyInput.HasFocus())
            {
                CommitAndClose();
                return;
            }
        }
        catch (Exception ex)
        {
            GD.PrintErr($"MobileInputOverlay: {ex}");
            SafeHideOverlay();
        }
    }

    public override void _Notification(int what)
    {
        if (_isOpen && what == NotificationWMGoBackRequest)
        {
            CommitAndClose();
        }
    }

    public override void _UnhandledInput(InputEvent @event)
    {
        if (!_isOpen)
        {
            return;
        }

        if (@event.IsActionPressed("ui_cancel"))
        {
            GetViewport()?.SetInputAsHandled();
            CommitAndClose();
        }
    }

    private static bool IsMobilePlatform() =>
        OS.HasFeature("mobile") || OS.HasFeature("android") || OS.HasFeature("ios");

    private static int GetMinKeyboardPx()
    {
        Vector2I windowSize = DisplayServer.WindowGetSize();
        return Math.Max(MinKeyboardPxFloor, windowSize.Y / 10);
    }

    private static bool ShouldEnable()
    {
        if (IsMobilePlatform())
        {
            return true;
        }

        return HasArgument(OS.GetCmdlineArgs(), MobileInputArg)
            || HasArgument(OS.GetCmdlineUserArgs(), MobileInputArg);
    }

    private static bool HasArgument(string[] args, string flag)
    {
        foreach (string arg in args)
        {
            if (string.Equals(arg, flag, StringComparison.Ordinal))
            {
                return true;
            }
        }

        return false;
    }

    private void BuildUi()
    {
        _root = new Control
        {
            Name = "OverlayRoot",
            Visible = false,
            MouseFilter = Control.MouseFilterEnum.Stop,
        };
        _root.SetAnchorsPreset(Control.LayoutPreset.FullRect);
        UiFont.Apply(_root);
        AddChild(_root);

        _dimmer = new ColorRect
        {
            Name = "Dimmer",
            Color = new Color(0.02f, 0.08f, 0.06f, 0.55f),
            MouseFilter = Control.MouseFilterEnum.Ignore,
        };
        _dimmer.SetAnchorsPreset(Control.LayoutPreset.FullRect);
        _root.AddChild(_dimmer);

        var dimmerHit = new Button
        {
            Name = "DimmerHit",
            Flat = true,
            FocusMode = Control.FocusModeEnum.None,
            MouseFilter = Control.MouseFilterEnum.Stop,
        };
        dimmerHit.SetAnchorsPreset(Control.LayoutPreset.FullRect);
        dimmerHit.AddThemeStyleboxOverride("normal", new StyleBoxEmpty());
        dimmerHit.AddThemeStyleboxOverride("hover", new StyleBoxEmpty());
        dimmerHit.AddThemeStyleboxOverride("pressed", new StyleBoxEmpty());
        dimmerHit.AddThemeStyleboxOverride("focus", new StyleBoxEmpty());
        dimmerHit.Pressed += CommitAndClose;
        _root.AddChild(dimmerHit);

        _bar = new PanelContainer
        {
            Name = "InputBar",
            ThemeTypeVariation = "WhiteRowCard",
            MouseFilter = Control.MouseFilterEnum.Stop,
        };
        _root.AddChild(_bar);

        var margin = new MarginContainer();
        margin.AddThemeConstantOverride("margin_left", 16);
        margin.AddThemeConstantOverride("margin_right", 16);
        margin.AddThemeConstantOverride("margin_top", 10);
        margin.AddThemeConstantOverride("margin_bottom", 10);
        _bar.AddChild(margin);

        var vbox = new VBoxContainer();
        vbox.AddThemeConstantOverride("separation", 6);
        margin.AddChild(vbox);

        _fieldLabel = new Label
        {
            Name = "FieldLabel",
            Visible = false,
        };
        _fieldLabel.AddThemeFontSizeOverride("font_size", 15);
        _fieldLabel.AddThemeColorOverride("font_color", new Color(0.067f, 0.420f, 0.294f, 1f));
        vbox.AddChild(_fieldLabel);

        var hbox = new HBoxContainer();
        hbox.AddThemeConstantOverride("separation", 10);
        vbox.AddChild(hbox);

        _proxyInput = new LineEdit
        {
            Name = "ProxyInput",
            SizeFlagsHorizontal = Control.SizeFlags.ExpandFill,
            CustomMinimumSize = new Vector2(0f, 46f),
            ClearButtonEnabled = true,
            KeepEditingOnTextSubmit = false,
        };
        _proxyInput.AddThemeFontSizeOverride("font_size", 20);
        _proxyInput.TextChanged += OnProxyTextChanged;
        _proxyInput.TextSubmitted += OnProxyTextSubmitted;
        hbox.AddChild(_proxyInput);

        _toggleSecretButton = new Button
        {
            Name = "ToggleSecretButton",
            CustomMinimumSize = new Vector2(72f, 46f),
            FocusMode = Control.FocusModeEnum.None,
            ThemeTypeVariation = "PearlButton",
            Text = "显示",
            Visible = false,
        };
        _toggleSecretButton.AddThemeFontSizeOverride("font_size", 16);
        _toggleSecretButton.Pressed += OnToggleSecretPressed;
        hbox.AddChild(_toggleSecretButton);

        _doneButton = new Button
        {
            Name = "DoneButton",
            CustomMinimumSize = new Vector2(96f, 46f),
            FocusMode = Control.FocusModeEnum.None,
            ThemeTypeVariation = "InlineEmeraldButton",
            Text = "完成",
        };
        _doneButton.AddThemeFontSizeOverride("font_size", 18);
        _doneButton.Pressed += CommitAndClose;
        hbox.AddChild(_doneButton);
    }

    private void OpenFor(LineEdit target)
    {
        try
        {
            int openKbPx = DisplayServer.VirtualKeyboardGetHeight();
            int minKbPx = GetMinKeyboardPx();

            _target = target;
            _isOpen = true;
            _sawKeyboardVisible = false;
            _barShown = false;
            _clearedResidualKb = openKbPx < minKbPx;
            _prevKbPx = openKbPx;
            _peakKbPx = 0;
            _openElapsed = 0.0;
            _hiddenKbElapsed = 0.0;

            string placeholder = target.PlaceholderText ?? string.Empty;
            string currentText = target.Text ?? string.Empty;

            _proxyInput.PlaceholderText = placeholder;
            _proxyInput.MaxLength = target.MaxLength;
            _proxyInput.Secret = target.Secret;
            if (!string.IsNullOrEmpty(target.SecretCharacter))
            {
                _proxyInput.SecretCharacter = target.SecretCharacter;
            }

            _proxyInput.VirtualKeyboardType = target.VirtualKeyboardType;
            _proxyInput.Text = currentText;

            string label = ResolveFieldLabel(target, placeholder);
            _fieldLabel.Text = label;
            _fieldLabel.Visible = !string.IsNullOrEmpty(label);

            _toggleSecretButton.Visible = target.Secret;
            _toggleSecretButton.Text = "显示";

            _root.Visible = true;
            if (IsMobilePlatform())
            {
                _bar.Visible = false;
            }
            else
            {
                _barShown = true;
                _bar.Visible = true;
                UpdateBarLayout(0);
            }

            _proxyInput.GrabFocus();
            _proxyInput.CaretColumn = currentText.Length;
        }
        catch (Exception ex)
        {
            GD.PrintErr($"MobileInputOverlay: {ex}");
            SafeHideOverlay();
        }
    }

    private static string ResolveFieldLabel(LineEdit target, string placeholder)
    {
        if (target.HasMeta(InputLabelMetaKey))
        {
            string meta = target.GetMeta(InputLabelMetaKey).AsString()?.Trim() ?? string.Empty;
            if (!string.IsNullOrEmpty(meta))
            {
                return meta;
            }
        }

        return placeholder.Trim();
    }

    private void OnProxyTextChanged(string newText)
    {
        if (!_isOpen || _target is null || !GodotObject.IsInstanceValid(_target))
        {
            return;
        }

        _target.Text = newText;
    }

    private void OnProxyTextSubmitted(string _)
    {
        CommitAndClose();
    }

    private void OnToggleSecretPressed()
    {
        int caret = _proxyInput.CaretColumn;
        bool nextSecret = !_proxyInput.Secret;
        _proxyInput.Secret = nextSecret;
        _toggleSecretButton.Text = nextSecret ? "显示" : "隐藏";

        _proxyInput.GrabFocus();
        _proxyInput.CaretColumn = Mathf.Clamp(caret, 0, (_proxyInput.Text ?? string.Empty).Length);
    }

    private void OnViewportSizeChanged()
    {
        if (_isOpen && _barShown)
        {
            UpdateBarLayout(DisplayServer.VirtualKeyboardGetHeight());
        }
    }

    private void CommitAndClose()
    {
        if (!_isOpen)
        {
            return;
        }

        try
        {
            LineEdit? target = _target;
            string finalText = _proxyInput.Text ?? string.Empty;

            _isOpen = false;
            _target = null;
            _sawKeyboardVisible = false;
            _barShown = false;
            _clearedResidualKb = false;
            _prevKbPx = 0;
            _peakKbPx = 0;
            _openElapsed = 0.0;
            _hiddenKbElapsed = 0.0;

            _proxyInput.ReleaseFocus();
            DisplayServer.VirtualKeyboardHide();
            _bar.Visible = false;
            _root.Visible = false;

            if (target is not null && GodotObject.IsInstanceValid(target))
            {
                target.Text = finalText;
                target.EmitSignal(LineEdit.SignalName.TextSubmitted, finalText);
            }
        }
        catch (Exception ex)
        {
            GD.PrintErr($"MobileInputOverlay: {ex}");
            SafeHideOverlay();
        }
    }

    private void SafeHideOverlay()
    {
        _isOpen = false;
        _target = null;
        _sawKeyboardVisible = false;
        _barShown = false;
        _clearedResidualKb = false;
        _prevKbPx = 0;
        _peakKbPx = 0;
        _openElapsed = 0.0;
        _hiddenKbElapsed = 0.0;
        if (GodotObject.IsInstanceValid(_bar))
        {
            _bar.Visible = false;
        }

        if (GodotObject.IsInstanceValid(_root))
        {
            _root.Visible = false;
        }
    }

    private void UpdateBarLayout(int kbPx)
    {
        if (_viewport is null || !GodotObject.IsInstanceValid(_viewport))
        {
            return;
        }

        Vector2 viewportSize = _viewport.GetVisibleRect().Size;
        Vector2I windowSize = DisplayServer.WindowGetSize();
        if (viewportSize.X <= 0f || viewportSize.Y <= 0f)
        {
            return;
        }

        float scaleY = windowSize.Y > 0 ? viewportSize.Y / windowSize.Y : 1f;
        float scaleX = windowSize.X > 0 ? viewportSize.X / windowSize.X : 1f;

        float insetLeft = 0f;
        float insetTop = 0f;
        float insetRight = 0f;

        Rect2I safeArea = DisplayServer.GetDisplaySafeArea();
        if (safeArea.Size.X > 0 && safeArea.Size.Y > 0
            && windowSize.X > 0 && windowSize.Y > 0
            && ShouldApplyDisplayInsets())
        {
            insetLeft = Math.Max(0, safeArea.Position.X) * scaleX;
            insetTop = Math.Max(0, safeArea.Position.Y) * scaleY;
            insetRight = Math.Max(0, windowSize.X - safeArea.End.X) * scaleX;
        }

        float leftMargin = HorizontalPadding + insetLeft;
        float rightMargin = HorizontalPadding + insetRight;
        float minTopY = TopSafePadding + insetTop;

        float barWidth = Mathf.Max(MinBarWidth, viewportSize.X - leftMargin - rightMargin);
        Vector2 minSize = _bar.GetCombinedMinimumSize();
        float barHeight = Mathf.Max(MinBarHeight, minSize.Y);

        float targetY;
        if (kbPx > 0)
        {
            float kbHeight = kbPx * scaleY;
            targetY = viewportSize.Y - kbHeight - barHeight - KeyboardGap;
            if (targetY < minTopY)
            {
                targetY = minTopY;
            }
        }
        else
        {
            targetY = minTopY;
        }

        _bar.Position = new Vector2(leftMargin, targetY);
        _bar.Size = new Vector2(barWidth, barHeight);
    }

    private static bool ShouldApplyDisplayInsets()
    {
        if (OS.HasFeature("mobile") || OS.HasFeature("android") || OS.HasFeature("ios"))
        {
            return true;
        }

        DisplayServer.WindowMode mode = DisplayServer.WindowGetMode();
        return mode is DisplayServer.WindowMode.Fullscreen or DisplayServer.WindowMode.ExclusiveFullscreen;
    }
}
