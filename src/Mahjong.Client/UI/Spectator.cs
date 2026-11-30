using Godot;
using Mahjong.Client.View;

namespace Mahjong.Client.UI;

/// <summary>
/// 观战只读占位界面（T-4 §6/C7）：只包含 <c>SpectatorBanner</c>（全知档显示「全知观战」，
/// 身份盲档显示「观战（身份盲）」）与 <c>StatusLine</c>，零按钮、不产生任何游戏命令。
/// </summary>
public partial class Spectator : Control
{
    /// <summary>全知观战标注（C7 判据文案）。</summary>
    public const string OmniscientBannerText = "全知观战";

    /// <summary>身份盲观战标注。</summary>
    public const string BlindBannerText = "观战（身份盲）";

    private Label? _banner;
    private Label? _statusLine;

    public override void _Ready()
    {
        UiFont.Apply(this);
        _banner = GetNodeOrNull<Label>("%SpectatorBanner") ?? GetNodeOrNull<Label>("SpectatorBanner");
        _statusLine = GetNodeOrNull<Label>("%StatusLine") ?? GetNodeOrNull<Label>("StatusLine");
    }

    /// <summary>按档位刷新观战标注与状态文本。</summary>
    /// <param name="omniscient">是否为全知观战。</param>
    /// <param name="status">当前状态文案。</param>
    public void SetState(bool omniscient, string status)
    {
        if (_banner is not null)
        {
            _banner.Text = omniscient ? OmniscientBannerText : BlindBannerText;
        }

        if (_statusLine is not null)
        {
            _statusLine.Text = status ?? string.Empty;
        }
    }
}
