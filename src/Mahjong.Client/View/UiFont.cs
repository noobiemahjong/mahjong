using Godot;

namespace Mahjong.Client.View;

/// <summary>
/// 中文 UI 字体与主题装配：读取随包 <c>MahjongTheme.tres</c> 挂到根 <see cref="Control"/>，向全部子控件级联。
/// 字体全部来自 <c>res://content/fonts/</c>，不回退系统字体；AOT 安全（无反射、无动态类型）。
/// </summary>
public static class UiFont
{
    /// <summary>统一主题资源路径；同时是 <c>project.godot</c> 的默认主题。</summary>
    public const string ThemePath = "res://Theme/MahjongTheme.tres";

    /// <summary>主题加载失败时的兜底默认字体。</summary>
    public const string DefaultFontPath = "res://content/fonts/DFYuanW7-GB2312.ttf";

    /// <summary>默认字号；最小正文字号。</summary>
    public const int DefaultFontSize = 24;

    private static Theme? _cached;

    /// <summary>把 <c>MahjongTheme.tres</c> 挂到目标控件；已有 Theme 被替换。</summary>
    /// <param name="target">承载界面的根控件。</param>
    /// <exception cref="ArgumentNullException"><paramref name="target"/> 为 null。</exception>
    public static void Apply(Control target)
    {
        ArgumentNullException.ThrowIfNull(target);
        target.Theme = Load();
    }

    /// <summary>
    /// 取统一主题：优先 <see cref="ThemePath"/>；资源缺失时用随包默认字体拼一个最小主题，仍不使用系统字体。
    /// </summary>
    public static Theme Load()
    {
        if (_cached is not null)
        {
            return _cached;
        }

        var theme = ResourceLoader.Exists(ThemePath) ? ResourceLoader.Load<Theme>(ThemePath) : null;
        if (theme is null)
        {
            GD.PushWarning($"UiFont: {ThemePath} not loadable, using bundled font only.");
            theme = new Theme { DefaultFontSize = DefaultFontSize };
            if (ResourceLoader.Exists(DefaultFontPath))
            {
                theme.DefaultFont = ResourceLoader.Load<Font>(DefaultFontPath);
            }
        }

        _cached = theme;
        return theme;
    }
}
