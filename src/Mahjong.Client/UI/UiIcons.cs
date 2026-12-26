using Godot;

namespace Mahjong.Client.UI;

/// <summary>
/// 程序化扁平几何 UI 图标与按钮样式辅助（无外部贴图依赖，AOT 安全）。
/// 与设置弹窗内的几何骰子图标保持同一抗锯齿绘制口径。
/// </summary>
internal static class UiIcons
{
    /// <summary>生成扁平剪贴板粘贴图标（圆角外框 + 顶部居中夹子 + 三条文本短线）。</summary>
    /// <param name="size">输出贴图边长（像素），推荐 48 以上以保证高分屏清晰。</param>
    /// <param name="fgColor">图标前景色。</param>
    public static ImageTexture CreateClipboardPasteTexture(int size, Color fgColor)
    {
        var image = Image.CreateEmpty(size, size, false, Image.Format.Rgba8);

        // 归一化坐标系 [0, 1]，线宽按比例自适应。
        float stroke = 0.075f;
        float halfStroke = stroke * 0.5f;

        // 剪贴板板面（圆角矩形描边，顶部留出夹子缺口）。
        float boardCx = 0.5f;
        float boardCy = 0.56f;
        float boardHx = 0.30f;
        float boardHy = 0.34f;
        float boardR = 0.075f;

        // 顶部夹子（实心小圆角矩形）。
        float clipCx = 0.5f;
        float clipCy = 0.21f;
        float clipHx = 0.145f;
        float clipHy = 0.072f;
        float clipR = 0.036f;

        // 夹子外侧白色/透明留白区域，让板面顶边在夹子处自然断开。
        float cutoutHx = clipHx + 0.035f;
        float cutoutHy = clipHy + 0.045f;

        // 内部三条文本横线。
        float[] lineYs = [0.47f, 0.60f, 0.73f];
        float[] lineHxs = [0.155f, 0.155f, 0.105f];
        float lineLeft = 0.345f;
        float lineHy = 0.032f;

        float aa = 1.2f / Math.Max(1, size);

        for (int y = 0; y < size; y++)
        {
            float ny = (y + 0.5f) / size;
            for (int x = 0; x < size; x++)
            {
                float nx = (x + 0.5f) / size;

                float dClip = RoundedRectSdf(nx - clipCx, ny - clipCy, clipHx, clipHy, clipR);
                float clipAlpha = Coverage(-dClip, aa);

                float dCut = RoundedRectSdf(nx - clipCx, ny - clipCy, cutoutHx, cutoutHy, clipR + 0.02f);
                float outsideCutout = Coverage(dCut, aa);

                float dBoard = RoundedRectSdf(nx - boardCx, ny - boardCy, boardHx, boardHy, boardR);
                float boardRing = MathF.Abs(dBoard) - halfStroke;
                float boardAlpha = Coverage(-boardRing, aa) * outsideCutout;

                float linesAlpha = 0f;
                for (int i = 0; i < lineYs.Length; i++)
                {
                    float cx = lineLeft + lineHxs[i];
                    float dLine = RoundedRectSdf(nx - cx, ny - lineYs[i], lineHxs[i], lineHy, lineHy);
                    linesAlpha = MathF.Max(linesAlpha, Coverage(-dLine, aa));
                }

                float alpha = MathF.Max(clipAlpha, MathF.Max(boardAlpha, linesAlpha));
                if (alpha <= 0f)
                {
                    image.SetPixel(x, y, Colors.Transparent);
                }
                else
                {
                    image.SetPixel(x, y, new Color(fgColor.R, fgColor.G, fgColor.B, fgColor.A * alpha));
                }
            }
        }

        return ImageTexture.CreateFromImage(image);
    }

    /// <summary>为粘贴图标按钮应用淡薄荷扁平圆角三态样式。</summary>
    public static void ApplyFlatIconButtonStyle(Button button, int radius = 8)
    {
        button.AddThemeStyleboxOverride(
            "normal",
            MakeFlatBox(new Color(0.955f, 0.980f, 0.968f, 1f), new Color(0.75f, 0.85f, 0.80f, 1f), 1, radius));
        button.AddThemeStyleboxOverride(
            "hover",
            MakeFlatBox(new Color(0.890f, 0.958f, 0.935f, 1f), new Color(0.400f, 0.890f, 0.933f, 0.95f), 1, radius));
        button.AddThemeStyleboxOverride(
            "pressed",
            MakeFlatBox(new Color(0.820f, 0.915f, 0.878f, 1f), new Color(0.067f, 0.420f, 0.294f, 1f), 1, radius));
        button.AddThemeStyleboxOverride("focus", new StyleBoxEmpty());
    }

    private static StyleBoxFlat MakeFlatBox(Color bg, Color border, int borderWidth, int radius)
    {
        var style = new StyleBoxFlat
        {
            BgColor = bg,
            BorderColor = border,
            CornerDetail = 8,
        };
        style.SetBorderWidthAll(borderWidth);
        style.SetCornerRadiusAll(radius);
        return style;
    }

    private static float RoundedRectSdf(float px, float py, float hx, float hy, float r)
    {
        float qx = MathF.Abs(px) - (hx - r);
        float qy = MathF.Abs(py) - (hy - r);
        float outX = MathF.Max(qx, 0f);
        float outY = MathF.Max(qy, 0f);
        float outside = MathF.Sqrt(outX * outX + outY * outY);
        float inside = MathF.Min(MathF.Max(qx, qy), 0f);
        return outside + inside - r;
    }

    private static float Coverage(float signedInside, float aa) =>
        Math.Clamp(0.5f + signedInside / MathF.Max(aa, 1e-5f), 0f, 1f);
}
