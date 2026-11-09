using Godot;

namespace Mahjong.Client.View;

/// <summary>
/// 中文 UI 的 CJK 字体装配：运行时创建 <see cref="SystemFont"/> 并挂到根 <see cref="Control"/> 的 <see cref="Theme"/> 上，
/// 向全部子控件级联。不新增 .ttf/.tres 资源，AOT 安全（无反射、无动态类型）。
/// </summary>
public static class UiFont
{
    /// <summary>把系统字体主题挂到目标控件；已有 Theme 被替换。</summary>
    /// <param name="target">承载界面的根控件。</param>
    /// <exception cref="ArgumentNullException"><paramref name="target"/> 为 null。</exception>
    public static void Apply(Control target)
    {
        ArgumentNullException.ThrowIfNull(target);

        var font = new SystemFont
        {
            FontNames = new[] { "Microsoft YaHei UI", "Microsoft YaHei", "SimHei", "Noto Sans CJK SC" },
            AllowSystemFallback = true,
        };
        target.Theme = new Theme { DefaultFont = font, DefaultFontSize = 16 };
    }
}
