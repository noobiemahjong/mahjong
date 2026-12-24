using Godot;

namespace Mahjong.Client.UI;

/// <summary>
/// 安全区边距容器：读取 <see cref="DisplayServer.GetDisplaySafeArea"/>，把设备安全区（刘海/挖孔/圆角/系统栏）
/// 映射到当前视口坐标系，与基础内边距相加后写回 <see cref="MarginContainer"/> 边距覆盖；
/// 视口尺寸变化时自动重算，保证 16:9 桌面、20:9 手机与 3:2 平板下交互控件不落入裁切区。
/// </summary>
public partial class SafeAreaContainer : MarginContainer
{
    [Export]
    public int BaseLeft { get; set; } = 28;

    [Export]
    public int BaseTop { get; set; } = 20;

    [Export]
    public int BaseRight { get; set; } = 28;

    [Export]
    public int BaseBottom { get; set; } = 20;

    /// <summary>是否叠加系统安全区缩进；嵌入在其他 <see cref="SafeAreaContainer"/> 内时置为 false 避免重复扣减。</summary>
    [Export]
    public bool ApplyDisplayInsets { get; set; } = true;

    private Viewport? _viewport;

    public override void _Ready()
    {
        _viewport = GetViewport();
        if (_viewport is not null)
        {
            _viewport.SizeChanged += ApplySafeArea;
        }

        ApplySafeArea();
    }

    public override void _ExitTree()
    {
        if (_viewport is not null && GodotObject.IsInstanceValid(_viewport))
        {
            _viewport.SizeChanged -= ApplySafeArea;
        }

        _viewport = null;
    }

    /// <summary>重新读取系统安全区并刷新四个方向的边距。</summary>
    public void ApplySafeArea()
    {
        int insetLeft = 0;
        int insetTop = 0;
        int insetRight = 0;
        int insetBottom = 0;

        Rect2I safeArea = DisplayServer.GetDisplaySafeArea();
        Vector2I windowSize = DisplayServer.WindowGetSize();
        Vector2 viewportSize = GetViewportRect().Size;

        if (ApplyDisplayInsets
            && safeArea.Size.X > 0 && safeArea.Size.Y > 0
            && windowSize.X > 0 && windowSize.Y > 0
            && viewportSize.X > 0f && viewportSize.Y > 0f
            && ShouldApplyDisplayInsets())
        {
            float scaleX = viewportSize.X / windowSize.X;
            float scaleY = viewportSize.Y / windowSize.Y;

            int rawLeft = Math.Max(0, safeArea.Position.X);
            int rawTop = Math.Max(0, safeArea.Position.Y);
            int rawRight = Math.Max(0, windowSize.X - safeArea.End.X);
            int rawBottom = Math.Max(0, windowSize.Y - safeArea.End.Y);

            insetLeft = Mathf.CeilToInt(rawLeft * scaleX);
            insetTop = Mathf.CeilToInt(rawTop * scaleY);
            insetRight = Mathf.CeilToInt(rawRight * scaleX);
            insetBottom = Mathf.CeilToInt(rawBottom * scaleY);
        }

        AddThemeConstantOverride("margin_left", BaseLeft + insetLeft);
        AddThemeConstantOverride("margin_top", BaseTop + insetTop);
        AddThemeConstantOverride("margin_right", BaseRight + insetRight);
        AddThemeConstantOverride("margin_bottom", BaseBottom + insetBottom);
    }

    /// <summary>
    /// 移动端始终应用安全区；桌面端仅在全屏模式下应用，避免窗口模式把系统任务栏高度误算为窗口内边距。
    /// </summary>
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
