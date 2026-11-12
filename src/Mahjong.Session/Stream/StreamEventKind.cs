namespace Mahjong.Session.Stream;

/// <summary>
/// 流层事件种类。数值是事件流协议常量，已发布后不得改动。
/// <see cref="Batch"/> 只作同 tick 多帧的封包标记，不作为 <see cref="StreamFrame.Kind"/> 出现；
/// <see cref="Deal"/> 与 <see cref="HandSync"/> 是本地专有种类，本地流保留，协议与回放顶层帧不写。
/// </summary>
public enum StreamEventKind : byte
{
    /// <summary>同 tick 子帧的封包标记；只用于封包头，不占 seq。</summary>
    Batch = 0x01,

    /// <summary>发牌：座位与起手牌；非本座降级为张数。</summary>
    Deal = 0x03,

    /// <summary>手牌全量同步；编码与降级同 <see cref="Deal"/>。</summary>
    HandSync = 0x04,

    /// <summary>一局开始：局号、庄家、发牌后牌墙张数与连庄次数。</summary>
    RoundStarted = 0x10,

    /// <summary>回合开始：座位与截止 tick。</summary>
    TurnStarted = 0x11,

    /// <summary>摸牌：座位、物理牌 id 与摸后牌墙张数；非本座牌 id 降级为 -1。</summary>
    Drew = 0x12,

    /// <summary>出牌：座位、弃牌槽位与物理牌 id。</summary>
    Discarded = 0x13,

    /// <summary>副露成立：碰、明杠、暗杠、补杠。</summary>
    Meld = 0x14,

    /// <summary>请求打开；广播给全部流，载荷无私密字段。</summary>
    RequestOpened = 0x15,

    /// <summary>请求结算；广播给全部流，载荷无私密字段。</summary>
    RequestClosed = 0x16,

    /// <summary>一局结束：赢家、四座净变化与计分动作。</summary>
    RoundEnded = 0x17,

    /// <summary>整场结束：四座总分、名次与回放 id。</summary>
    GameEnded = 0x18,

    /// <summary>座位状态变化。</summary>
    SeatStateChanged = 0x19,

    /// <summary>翻马：马牌座位与物理牌 id；四座与观战者同一载荷。</summary>
    HorseRevealed = 0x1A,

    /// <summary>摊牌：座位与手牌物理牌 id 序列；四座与观战者同一载荷，不做可见性降级。</summary>
    Reveal = 0x1B,

    /// <summary>手牌张数：座位与张数，2 字节；广播四流同载荷。</summary>
    HandCount = 0x1C,
}
