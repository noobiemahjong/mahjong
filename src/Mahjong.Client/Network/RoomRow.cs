using Godot;
using Mahjong.Client.Audio;
using Mahjong.Core.Content;
using Mahjong.Session.Network.Discovery;

namespace Mahjong.Client.Network;

/// <summary>
/// 房间列表的一行：把 <see cref="RoomRowModel"/> 的展示字段写进标签，并按可加入性切换「加入」「观战」按钮与悬停提示。
/// 行内不含发现与连接逻辑，也不装配字体；点击只抛事件，候选由 <see cref="RoomList"/> 按行键取。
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
    private Button _spectate = null!;

    /// <summary>行内「加入」被点：订阅方按行取候选后发起玩家加入。</summary>
    public event Action? JoinPressed;

    /// <summary>行内「观战」被点：订阅方按行取候选后以 <c>HandshakeRoles.Spectator</c> 观战角色加入（只到大厅，画面归 T-4）。</summary>
    public event Action? SpectatePressed;

    /// <summary>解析固定节点；节点路径与场景一一对应，缺失即场景损坏。</summary>
    public override void _Ready()
    {
        _roomName = GetNode<Label>("%RoomName");
        _hostName = GetNode<Label>("%HostName");
        _players = GetNode<Label>("%Players");
        _version = GetNode<Label>("%Version");
        _state = GetNode<Label>("%State");
        _lock = GetNode<Label>("%Lock");
        _join = GetNode<Button>("%Join");
        _spectate = GetNode<Button>("%Spectate");

        // 加入按钮贴图 ui_btn_join.png 自带「加入房间」文字，避免叠加重影。
        _join.Text = string.Empty;
        _spectate.Text = "观战";
        _join.Pressed += () =>
        {
            AudioManager.Instance?.PlaySfx(SfxKind.Button);
            JoinPressed?.Invoke();
        };
        _spectate.Pressed += () =>
        {
            AudioManager.Instance?.PlaySfx(SfxKind.Button);
            SpectatePressed?.Invoke();
        };
    }

    /// <summary>
    /// 用行模型刷新文本与按钮可用性；只做赋值与 <see cref="BaseButton.Disabled"/> 切换。
    /// 观战不看满员/对局中，只要求版本兼容（<paramref name="canSpectate"/> 由调用方按候选给）。
    /// </summary>
    /// <param name="model">发现结果的展示模型；不得为 null。</param>
    /// <param name="canSpectate">该房间是否允许观战（版本兼容即可）。</param>
    /// <param name="canJoinPasswordRoom">是否为需要密码但当前可点击加入的房间（版本兼容、未满且未开局）。</param>
    /// <exception cref="ArgumentNullException"><paramref name="model"/> 为 null。</exception>
    public void Assign(RoomRowModel model, bool canSpectate, bool canJoinPasswordRoom = false)
    {
        ArgumentNullException.ThrowIfNull(model);

        _roomName.Text = model.RoomName;
        _hostName.Text = model.HostName;
        _players.Text = model.Players.ToString() + "/" + model.MaxPlayers.ToString();
        _version.Text = "v" + model.ProtocolVersion.ToString() + " / r" + model.RulesVersion.ToString();
        _state.Text = model.StatusText;
        _lock.Text = model.HasPassword ? "锁" : string.Empty;
        _join.Disabled = !(model.CanJoin || canJoinPasswordRoom);
        _join.TooltipText = string.IsNullOrWhiteSpace(model.StatusText) ? "加入房间" : model.StatusText;
        _spectate.Disabled = !canSpectate;
        _spectate.TooltipText = string.IsNullOrWhiteSpace(model.StatusText) ? "观战" : model.StatusText;
    }

    /// <summary>兼容旧调用：观战可用性退化为「可加入或对局中」（调用方拿不到版本门控结果时）。</summary>
    /// <param name="model">发现结果的展示模型。</param>
    /// <exception cref="ArgumentNullException"><paramref name="model"/> 为 null。</exception>
    public void Assign(RoomRowModel model) => Assign(model, model.CanJoin || model.IsPlaying);
}
