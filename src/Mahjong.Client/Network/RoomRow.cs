using Godot;
using Mahjong.Session.Network.Discovery;

namespace Mahjong.Client.Network;

/// <summary>
/// 房间列表的一行：把 <see cref="RoomRowModel"/> 的展示字段写进标签，并按可加入性切换「加入」按钮与悬停提示。
/// 行内不含发现与连接逻辑，也不装配字体。
/// </summary>
public partial class RoomRow : Control
{
    private Label _roomName = null!;
    private Label _hostName = null!;
    private Label _players = null!;
    private Label _version = null!;
    private Label _state = null!;
    private Label _lock = null!;
    private Button _join = null!;

    /// <summary>解析固定节点；节点路径与场景一一对应，缺失即场景损坏。</summary>
    public override void _Ready()
    {
        _roomName = GetNode<Label>("RoomName");
        _hostName = GetNode<Label>("HostName");
        _players = GetNode<Label>("Players");
        _version = GetNode<Label>("Version");
        _state = GetNode<Label>("State");
        _lock = GetNode<Label>("Lock");
        _join = GetNode<Button>("Join");
    }

    /// <summary>
    /// 用行模型刷新文本与按钮可用性；只做赋值与 <see cref="BaseButton.Disabled"/> 切换。
    /// </summary>
    /// <param name="model">发现结果的展示模型；不得为 null。</param>
    /// <exception cref="ArgumentNullException"><paramref name="model"/> 为 null。</exception>
    public void Assign(RoomRowModel model)
    {
        ArgumentNullException.ThrowIfNull(model);

        _roomName.Text = model.RoomName;
        _hostName.Text = model.HostName;
        _players.Text = model.Players.ToString() + "/" + model.MaxPlayers.ToString();
        _version.Text = "v" + model.ProtocolVersion.ToString() + " / r" + model.RulesVersion.ToString();
        _state.Text = model.StatusText;
        _lock.Text = model.HasPassword ? "锁" : string.Empty;
        _join.Disabled = !model.CanJoin;
        _join.TooltipText = model.StatusText;
    }
}
