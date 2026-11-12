using Godot;
using Mahjong.Client.Network;
using Mahjong.Client.View;

namespace Mahjong.Client.UI;

/// <summary>
/// 房主占位界面（T-2 §7）：只放状态文本与按钮，中文经 <see cref="UiFont.Apply"/>。
/// 宿主已在 <see cref="Startup._Ready"/> 内由 <see cref="LanHostMode.Start"/> 启动，本场景只显示端口/房间码、
/// 透传大厅设置（全知观战）与退出；不建会话、不碰套接字。
/// </summary>
public partial class LanHost : Control
{
    private LanHostMode? _mode;

    private Label _title = null!;
    private Label _roomLine = null!;
    private Label _statusLine = null!;
    private Label _hintLine = null!;
    private Button _startButton = null!;
    private Button _omniscientToggle = null!;
    private Button _quitButton = null!;

    /// <summary>装配节点、接信号，并把已启动的宿主信息写到状态文本。</summary>
    public override void _Ready()
    {
        UiFont.Apply(this);

        _title = GetNode<Label>("Title");
        _roomLine = GetNode<Label>("RoomLine");
        _statusLine = GetNode<Label>("StatusLine");
        _hintLine = GetNode<Label>("HintLine");
        _startButton = GetNode<Button>("StartButton");
        _omniscientToggle = GetNode<Button>("OmniscientToggle");
        _quitButton = GetNode<Button>("QuitButton");

        _title.Text = "局域网房主";
        _startButton.Text = "开始对局";
        _omniscientToggle.Text = "全知观战";
        _quitButton.Text = "退出";
        _hintLine.Text = "本机玩家接入后可开局；房主内嵌会话归后续档位。";

        _omniscientToggle.ButtonPressed = false;
        _omniscientToggle.Toggled += OnOmniscientToggled;
        _startButton.Pressed += OnStartPressed;
        _quitButton.Pressed += OnQuitPressed;

        LanHostOptions? options = Startup.HostOptions;
        LanHostMode? mode = Startup.HostMode;
        if (options is null || mode is null)
        {
            _mode = null;
            _roomLine.Text = "房间码：—";
            _statusLine.Text = "宿主未启动：缺少 --host 参数。";
            _startButton.Disabled = true;
            _omniscientToggle.Disabled = true;
            return;
        }

        _mode = mode;
        _roomLine.Text = "房间码：" + (options.RoomCode.Length == 0 ? "单房" : options.RoomCode)
            + "   发现端口：" + options.DiscoveryPort
            + "   游戏端口：" + mode.GamePort;
        _statusLine.Text = "已启动，等待玩家加入。";
    }

    /// <summary>全知观战开关：仅 Waiting 期生效（D-M2-45），改后由宿主在下一拍重发大厅态。</summary>
    /// <param name="pressed">按钮是否按下。</param>
    private void OnOmniscientToggled(bool pressed)
    {
        if (_mode is null)
        {
            return;
        }

        bool applied = _mode.TryUpdateLobbySettings(null, pressed);
        _statusLine.Text = applied
            ? (pressed ? "已开启全知观战。" : "已关闭全知观战。")
            : "对局已开始，设置未生效。";
    }

    /// <summary>开局：本机玩家尚无连接，发给玩家客户端（房主内嵌会话归 T-3/T-5）。</summary>
    private void OnStartPressed()
    {
        _statusLine.Text = "本机玩家尚未接入，Start 未发送。";
    }

    /// <summary>退出客户端进程；宿主随进程结束。</summary>
    private void OnQuitPressed() => GetTree().Quit();
}