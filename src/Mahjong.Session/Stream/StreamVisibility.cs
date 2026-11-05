namespace Mahjong.Session.Stream;

/// <summary>流的观察视角，决定手牌类事件的编码口径。</summary>
public enum StreamVisibility : byte
{
    /// <summary>座位视角：只看本座位手牌的物理牌 id，其余座位降级。</summary>
    Seat = 0,

    /// <summary>观战视角：身份盲，看不到任何座位手牌。</summary>
    Spectator = 1,

    /// <summary>全景视角：不过滤，供录制与回放重建。</summary>
    Panorama = 2,
}
