using Godot;

namespace Mahjong.Client.UI;

/// <summary>
/// 连接中遮罩（`ui_connecting.png` + 旋转 `ui_spinner_overlay.png`）：
/// 连接发起时显示并阻挡底层点击，收到 Welcome / Reject / 失败后自动隐藏。
/// </summary>
public partial class ConnectingOverlay : Control
{
    private const float SpinRadiansPerSecond = 3.2f;

    private TextureRect _spinner = null!;
    private Label _messageLabel = null!;

    public override void _Ready()
    {
        _spinner = GetNode<TextureRect>("%Spinner");
        _messageLabel = GetNode<Label>("%MessageLabel");
        Visible = false;
    }

    public override void _Process(double delta)
    {
        if (!Visible || _spinner is null)
        {
            return;
        }

        _spinner.PivotOffset = _spinner.Size * 0.5f;
        _spinner.Rotation += (float)delta * SpinRadiansPerSecond;
    }

    /// <summary>显示连接中遮罩并更新提示文案。</summary>
    public void ShowConnecting(string message = "正在连接…")
    {
        if (_messageLabel is not null)
        {
            _messageLabel.Text = string.IsNullOrWhiteSpace(message) ? "正在连接…" : message;
        }

        Visible = true;
    }

    /// <summary>隐藏连接中遮罩。</summary>
    public void HideConnecting()
    {
        Visible = false;
    }
}
