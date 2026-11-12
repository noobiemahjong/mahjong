using Mahjong.Core.Flow;
using Mahjong.Core.Rules;

namespace Mahjong.Session.Stream;

/// <summary>
/// 未编码的源事件：一条事件在六条流之间共享的字段并集，包含可见性降级所需的真实牌 id。
/// 除 <see cref="Seq"/> 由缓冲在追加时分配外，其余字段在产出时填好；数组字段在产出时复制，之后不再改写。
/// </summary>
internal sealed class StreamSourceEvent
{
    /// <summary>全局事件序号，由缓冲在追加时分配，从 1 起单调递增。</summary>
    public long Seq { get; set; }

    /// <summary>产出该事件的逻辑 tick。</summary>
    public long Tick { get; set; }

    /// <summary>会话事件种类。</summary>
    public SessionEventKind Kind { get; set; }

    /// <summary>主座位：回合/摸牌/出牌/副露/发牌的座位，翻马事件的马牌座位。</summary>
    public byte Seat { get; set; }

    /// <summary>局号 1–8。</summary>
    public byte RoundNo { get; set; }

    /// <summary>庄家座位 0–3。</summary>
    public byte BankerSeat { get; set; }

    /// <summary>牌墙张数：发牌后或摸牌后的剩余张数。</summary>
    public ushort WallCount { get; set; }

    /// <summary>本局连庄次数。</summary>
    public byte DealerStreak { get; set; }

    /// <summary>截止 tick：回合或请求的截止时间。</summary>
    public long DeadlineTick { get; set; }

    /// <summary>摸牌的物理牌 id；仅 <see cref="SessionEventKind.Drew"/> 使用。</summary>
    public int TileId { get; set; }

    /// <summary>弃牌槽位。</summary>
    public ushort Slot { get; set; }

    /// <summary>16 位物理牌 id：出牌与翻马使用。</summary>
    public ushort TileId16 { get; set; }

    /// <summary>副露种类。</summary>
    public MeldKind MeldKind { get; set; }

    /// <summary>副露取牌的目标座位 0–3；暗杠与补杠没有目标座位。</summary>
    public byte TargetSeat { get; set; }

    /// <summary>请求快照：请求打开与请求结算使用。</summary>
    public PendingRequest Request { get; set; }

    /// <summary>请求结算种类。</summary>
    public RequestOutcomeKind Outcome { get; set; }

    /// <summary>请求结算携带的实际应答命令；未应答为 null。</summary>
    public GameCommand? Answer { get; set; }

    /// <summary>一局赢家座位 0–3；-1 表示流局。</summary>
    public sbyte WinnerSeat { get; set; }

    /// <summary>一局计分动作聚合。</summary>
    public ScoreActionType ActionType { get; set; }

    /// <summary>座位状态编码：0 Online、1 Grace、2 Bot、3 Offline。</summary>
    public byte State { get; set; }

    /// <summary>手牌张数；手牌计数事件（<see cref="SessionEventKind.HandCount"/>）使用。</summary>
    public byte HandCount { get; set; }

    /// <summary>手牌物理牌 id 序列；发牌与手牌同步使用。</summary>
    public ushort[]? TileIds { get; set; }

    /// <summary>四座分数：一局净变化或整场总分，下标即座位号。</summary>
    public short[]? Scores { get; set; }

    /// <summary>四座名次，值在 0–3。</summary>
    public byte[]? Ranking { get; set; }

    /// <summary>回放 id；未录制为空串。</summary>
    public string? ReplayId { get; set; }
}
