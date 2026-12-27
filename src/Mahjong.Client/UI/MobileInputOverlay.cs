using Godot;
using Mahjong.Client.Audio;
using Mahjong.Client.View;
using Mahjong.Core.Content;
using Mahjong.Session.Network;

namespace Mahjong.Client.UI;

/// <summary>
/// 移动端全局悬浮输入条（Autoload）：在 <see cref="_Process"/> 中轮询 <see cref="Viewport.GuiGetFocusOwner"/>，
/// 仅在移动端软键盘实际弹起时接管可编辑业务 <see cref="LineEdit"/>，因此外接实体键盘不弹软键盘时直接在原框输入、不弹浮层；
/// 桌面端可通过命令行参数 <see cref="MobileInputArg"/> 强制开启预览。
/// 关闭时统一按「确认保留」处理：写回目标文本并触发 <see cref="LineEdit.SignalName.TextSubmitted"/>。
/// </summary>
public partial class MobileInputOverlay : CanvasLayer
{
    /// <summary>目标 <see cref="LineEdit"/> 上用于指定常驻字段标题的元数据键。</summary>
    public const string InputLabelMetaKey = "input_label";

    /// <summary>目标 <see cref="LineEdit"/> 上用于控制悬浮输入条是否显示粘贴图标按钮的元数据键。</summary>
    public const string AllowPasteMetaKey = "allow_paste";

    /// <summary>目标 <see cref="LineEdit"/> 上用于指定粘贴规范化模式的元数据键。</summary>
    public const string PasteModeMetaKey = "paste_mode";

    /// <summary>房间码粘贴模式：粘贴后执行 <see cref="RoomCodeGenerator.Normalize"/>。</summary>
    public const string PasteModeRoomCode = "room_code";

    /// <summary>桌面端强制启用悬浮输入条的命令行参数。</summary>
    public const string MobileInputArg = "--mobile-input";

    private const int OverlayLayer = 200;
    private const float HorizontalPadding = 20f;
    private const float TopSafePadding = 12f;
    private const float KeyboardGap = 8f;
    private const float MinBarWidth = 320f;
    private const float MinBarHeight = 84f;
    private const double KeyboardHideDebounceSeconds = 0.18;
    private const double OpenSettleGuardSeconds = 0.45;
    private const double CloseKbClearTimeoutSeconds = 0.50;
    private const int MinKeyboardPxFloor = 60;

    private Viewport? _viewport;
    private Control _root = null!;
    private ColorRect _dimmer = null!;
    private PanelContainer _bar = null!;
    private Label _fieldLabel = null!;
    private LineEdit _proxyInput = null!;
    private Button _pasteButton = null!;
    private Button _toggleSecretButton = null!;
    private Button _doneButton = null!;

    private LineEdit? _target;
    private string _pasteMode = string.Empty;
    private bool _enabled;
    private bool _isOpen;
    private bool _sawKeyboardVisible;
    private bool _barShown;
    private bool _waitForKbClearAfterClose;
    private int _peakKbPx;
    private int _idlePrevKbPx;
    private double _openElapsed;
    private double _hiddenKbElapsed;
    private double _closedElapsed;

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

                if (IsMobilePlatform())
                {
                    int idleKbPx = DisplayServer.VirtualKeyboardGetHeight();
                    int idleMinKbPx = GetMinKeyboardPx();
                    if (_waitForKbClearAfterClose)
                    {
                        _closedElapsed += delta;
                        if (idleKbPx < idleMinKbPx || idleKbPx > _idlePrevKbPx || _closedElapsed >= CloseKbClearTimeoutSeconds)
                        {
                            _waitForKbClearAfterClose = false;
                        }
                    }

                    bool keyboardActive = !_waitForKbClearAfterClose && idleKbPx >= idleMinKbPx;
                    _idlePrevKbPx = idleKbPx;
                    if (!keyboardActive)
                    {
                        return;
                    }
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

            if (!IsMobilePlatform())
            {
                UpdateBarLayout(0);
                return;
            }

            _openElapsed += delta;
            int kbPx = DisplayServer.VirtualKeyboardGetHeight();
            int minKbPx = GetMinKeyboardPx();
            bool isCollapsed = _sawKeyboardVisible && _peakKbPx > 0 && kbPx <= (int)(_peakKbPx * 0.35f);

            if (kbPx >= minKbPx && !isCollapsed)
            {
                _sawKeyboardVisible = true;
                _peakKbPx = Math.Max(_peakKbPx, kbPx);
                _hiddenKbElapsed = 0.0;
                UpdateBarLayout(kbPx);
            }
            else if (_openElapsed >= OpenSettleGuardSeconds && _sawKeyboardVisible)
            {
                _hiddenKbElapsed += delta;
                if (_hiddenKbElapsed >= KeyboardHideDebounceSeconds)
                {
                    CommitAndClose();
                    return;
                }
            }

            if (_openElapsed >= OpenSettleGuardSeconds && _sawKeyboardVisible && !_proxyInput.HasFocus())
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

        _pasteButton = new Button
        {
            Name = "PasteButton",
            CustomMinimumSize = new Vector2(46f, 46f),
            FocusMode = Control.FocusModeEnum.None,
            TooltipText = "从剪贴板粘贴",
            Visible = false,
        };
        UiIcons.ApplyFlatIconButtonStyle(_pasteButton, radius: 8);
        _pasteButton.Pressed += OnPastePressed;
        var pasteIcon = new TextureRect
        {
            Name = "PasteIcon",
            Texture = UiIcons.CreateClipboardPasteTexture(48, new Color(0.067f, 0.420f, 0.294f, 1f)),
            MouseFilter = Control.MouseFilterEnum.Ignore,
            ExpandMode = TextureRect.ExpandModeEnum.IgnoreSize,
            StretchMode = TextureRect.StretchModeEnum.KeepAspectCentered,
        };
        pasteIcon.SetAnchorsPreset(Control.LayoutPreset.FullRect);
        pasteIcon.OffsetLeft = 10f;
        pasteIcon.OffsetTop = 10f;
        pasteIcon.OffsetRight = -10f;
        pasteIcon.OffsetBottom = -10f;
        _pasteButton.AddChild(pasteIcon);
        hbox.AddChild(_pasteButton);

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
            int openKbPx = IsMobilePlatform() ? DisplayServer.VirtualKeyboardGetHeight() : 0;

            _target = target;
            _isOpen = true;
            _barShown = true;
            _openElapsed = 0.0;
            _hiddenKbElapsed = 0.0;
            _waitForKbClearAfterClose = false;
            _closedElapsed = 0.0;

            if (IsMobilePlatform())
            {
                _sawKeyboardVisible = true;
                _peakKbPx = openKbPx;
            }
            else
            {
                _sawKeyboardVisible = false;
                _peakKbPx = 0;
            }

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

            bool allowPaste = target.HasMeta(AllowPasteMetaKey) && target.GetMeta(AllowPasteMetaKey).AsBool();
            _pasteMode = target.HasMeta(PasteModeMetaKey)
                ? (target.GetMeta(PasteModeMetaKey).AsString()?.Trim() ?? string.Empty)
                : string.Empty;
            _pasteButton.Visible = allowPaste;

            _toggleSecretButton.Visible = target.Secret;
            _toggleSecretButton.Text = "显示";

            _root.Visible = true;
            _bar.Visible = true;
            UpdateBarLayout(openKbPx);

            // 临时禁用目标框虚拟键盘，避免切焦点时触发目标失焦发送多余的 virtual_keyboard_hide()。
            bool prevTargetVkEnabled = target.VirtualKeyboardEnabled;
            target.VirtualKeyboardEnabled = false;
            try
            {
                _proxyInput.GrabFocus();
                _proxyInput.CaretColumn = currentText.Length;
            }
            finally
            {
                if (GodotObject.IsInstanceValid(target))
                {
                    target.VirtualKeyboardEnabled = prevTargetVkEnabled;
                }
            }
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

    private void OnPastePressed()
    {
        AudioManager.Instance?.PlaySfx(SfxKind.Button);
        string raw = DisplayServer.ClipboardGet()?.Trim() ?? string.Empty;
        if (string.IsNullOrEmpty(raw))
        {
            return;
        }

        if (string.Equals(_pasteMode, PasteModeRoomCode, StringComparison.Ordinal))
        {
            raw = RoomCodeGenerator.Normalize(raw);
        }

        if (_proxyInput.MaxLength > 0 && raw.Length > _proxyInput.MaxLength)
        {
            raw = raw[.._proxyInput.MaxLength];
        }

        _proxyInput.Text = raw;
        if (_target is not null && GodotObject.IsInstanceValid(_target))
        {
            _target.Text = raw;
        }

        _proxyInput.GrabFocus();
        _proxyInput.CaretColumn = raw.Length;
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
            UpdateBarLayout(IsMobilePlatform() ? DisplayServer.VirtualKeyboardGetHeight() : 0);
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
            _pasteMode = string.Empty;
            _sawKeyboardVisible = false;
            _barShown = false;
            _peakKbPx = 0;
            _openElapsed = 0.0;
            _hiddenKbElapsed = 0.0;
            _waitForKbClearAfterClose = true;
            _closedElapsed = 0.0;
            _idlePrevKbPx = DisplayServer.VirtualKeyboardGetHeight();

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
        _pasteMode = string.Empty;
        _sawKeyboardVisible = false;
        _barShown = false;
        _peakKbPx = 0;
        _openElapsed = 0.0;
        _hiddenKbElapsed = 0.0;
        _waitForKbClearAfterClose = true;
        _closedElapsed = 0.0;
        _idlePrevKbPx = DisplayServer.VirtualKeyboardGetHeight();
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
        if (IsMobilePlatform())
        {
            return true;
        }

        DisplayServer.WindowMode mode = DisplayServer.WindowGetMode();
        return mode is DisplayServer.WindowMode.Fullscreen or DisplayServer.WindowMode.ExclusiveFullscreen;
    }
}
