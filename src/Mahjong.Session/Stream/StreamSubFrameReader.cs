using System.Buffers.Binary;

namespace Mahjong.Session.Stream;

/// <summary>
/// 子帧读取用途档。两档的长度表相同，只有可接受的类型集合不同。
/// </summary>
public enum SubFrameProfile
{
    /// <summary>回放档：接受 <c>0x03</c> 与 <c>0x10</c>–<c>0x1C</c>；<c>0x04</c> 按回放契约拒收。</summary>
    Replay,

    /// <summary>实时档：接受 <c>0x03</c>、<c>0x04</c> 与 <c>0x10</c>–<c>0x1C</c>。</summary>
    Live,
}

/// <summary>
/// 子帧读取的失败分类。<see cref="None"/> 表示成功。
/// </summary>
public enum SubFrameError
{
    /// <summary>读取成功。</summary>
    None,

    /// <summary>类型不在该档的可接受集合内。</summary>
    Unsupported,

    /// <summary>窗口内字节不足以容纳该子帧的头部或 payload；所需字节数见 requiredBytes。</summary>
    Truncated,

    /// <summary>RequestClosed 的 answerLength 字段既不是 0 也不是 5。</summary>
    BadAnswerLength,
}

/// <summary>
/// Batch 子帧读取器：<c>[u8 eventType][payload]</c> 无长度前缀，payload 长度由种类与自带计数字段决定。
/// 长度表是协议常量（protocol §3、T-2c §4 D1）：<c>Deal/HandSync</c> 本座可见时 2 + 2×count（payload[1]），
/// 不可见时只有 <c>seat, count</c> 两字节（与 <c>HandCount</c> 同布局，count 不参与长度）；判据是传入策略的
/// <see cref="VisibilityPolicy.CanSeeTileOf"/>，与编码侧同一判据。其余：<c>Reveal</c> 2 + 2×count（payload[1]，
/// 公开事件不读策略）、<c>RoundStarted</c> 5、<c>TurnStarted</c> 9、<c>Drew</c> 7、<c>Discarded</c> 5、
/// <c>Meld</c> 4 + 2×count（payload[2]）、<c>RequestOpened</c> 20、<c>RequestClosed</c> 11 + answerLength
/// （payload[9..11]，0 或 5）、<c>RoundEnded</c> 19、<c>GameEnded</c> 21 + payload[20]、
/// <c>SeatStateChanged</c> 2、<c>HorseRevealed</c> 3、<c>HandCount</c> 2。
/// 只做布局与类型过滤，不解释 payload 字段语义，也不改写入参字节。
/// </summary>
public static class StreamSubFrameReader
{
    /// <summary>
    /// 判断类型在给定档位是否可读。未知类型两档都拒；<c>0x04</c> 只在 <see cref="SubFrameProfile.Live"/> 档可读。
    /// </summary>
    /// <param name="type">子帧类型字节。</param>
    /// <param name="profile">用途档。</param>
    /// <returns>可读返回 true。</returns>
    public static bool IsSupported(byte type, SubFrameProfile profile)
    {
        if (type == (byte)StreamEventKind.Deal)
        {
            return true;
        }

        if (profile == SubFrameProfile.Live && type == (byte)StreamEventKind.HandSync)
        {
            return true;
        }

        return type >= (byte)StreamEventKind.RoundStarted && type <= (byte)StreamEventKind.HandCount;
    }

    /// <summary>
    /// 读取一个子帧。<paramref name="offset"/> 指向类型字节，<paramref name="available"/> 是从该位置起的窗口字节数
    /// （含类型字节）；窗口外的字节一律不看。成功时 <paramref name="payload"/> 是 <paramref name="data"/> 的原内存切片，
    /// 不复制。<c>Deal</c>/<c>HandSync</c> 的长度由 <paramref name="policy"/> 决定：可见该座手牌为
    /// 2 + 2×count，不可见为 2 字节降级形态（count 不参与长度）；<c>Reveal</c> 恒为全量形态，不读策略。
    /// </summary>
    /// <param name="data">批 payload 或更大的缓冲；下标从 <paramref name="offset"/> 起算。</param>
    /// <param name="offset">类型字节在 <paramref name="data"/> 中的下标。</param>
    /// <param name="available">从 <paramref name="offset"/> 起可用的字节数，含类型字节；&lt;= 0 视为截断。</param>
    /// <param name="profile">用途档，决定可接受的类型集合。</param>
    /// <param name="policy">该流的可见性策略；只影响 <c>Deal</c>/<c>HandSync</c> 的 payload 长度。</param>
    /// <param name="consumed">成功时为该子帧占用的字节数（1 + payload 长度），失败时为 0。</param>
    /// <param name="eventType">窗口首字节的类型；窗口为空时为 0。</param>
    /// <param name="payload">成功时为 payload 切片（不复制）；失败时为空。</param>
    /// <param name="error">失败分类；成功时为 <see cref="SubFrameError.None"/>。</param>
    /// <param name="requiredBytes">
    /// 仅供调用方拼错误文案：<see cref="SubFrameError.Truncated"/> 时为不足的段所需 payload 字节数
    /// （头部不足给头部长度，payload 不足给整段长度），其余分类为 0。
    /// </param>
    /// <returns>
    /// 布局合法且类型在该档可读返回 true。失败返回 false：<paramref name="error"/> 与
    /// <paramref name="requiredBytes"/> 仍有效；<paramref name="consumed"/> 恒为 0、<paramref name="payload"/> 为空；
    /// <paramref name="eventType"/> 在窗口可读（<paramref name="available"/> ≥ 1 且窗口落在
    /// <paramref name="data"/> 内）时为窗口首字节，窗口不可读时为 0。
    /// </returns>
    /// <exception cref="ArgumentNullException"><paramref name="policy"/> 为 null。</exception>
    public static bool TryRead(
        ReadOnlyMemory<byte> data,
        int offset,
        int available,
        SubFrameProfile profile,
        VisibilityPolicy policy,
        out int consumed,
        out byte eventType,
        out ReadOnlyMemory<byte> payload,
        out SubFrameError error,
        out int requiredBytes)
    {
        ArgumentNullException.ThrowIfNull(policy);

        consumed = 0;
        eventType = 0;
        payload = default;
        error = SubFrameError.None;
        requiredBytes = 0;

        // 窗口必须整体落在 data 内，否则连类型字节都不可信。
        if (offset < 0 || available <= 0 || available > data.Length || offset > data.Length - available)
        {
            error = SubFrameError.Truncated;
            requiredBytes = 1;
            return false;
        }

        ReadOnlySpan<byte> body = data.Span.Slice(offset + 1, available - 1);
        byte type = data.Span[offset];
        eventType = type;
        if (!IsSupported(type, profile))
        {
            error = SubFrameError.Unsupported;
            return false;
        }

        int window = body.Length;
        int payloadBytes;
        switch (type)
        {
            case (byte)StreamEventKind.Deal:
            case (byte)StreamEventKind.HandSync:
                if (window < 2)
                {
                    error = SubFrameError.Truncated;
                    requiredBytes = 2;
                    return false;
                }

                // payload[0] 是座位：看得见该座手牌才是全量形态，否则只有 seat+count 两字节。
                payloadBytes = policy.CanSeeTileOf(body[0]) ? 2 + (body[1] * 2) : 2;
                break;
            case (byte)StreamEventKind.Reveal:
                if (window < 2)
                {
                    error = SubFrameError.Truncated;
                    requiredBytes = 2;
                    return false;
                }

                payloadBytes = 2 + (body[1] * 2);
                break;
            case (byte)StreamEventKind.RoundStarted:
                payloadBytes = 5;
                break;
            case (byte)StreamEventKind.TurnStarted:
                payloadBytes = 9;
                break;
            case (byte)StreamEventKind.Drew:
                payloadBytes = 7;
                break;
            case (byte)StreamEventKind.Discarded:
                payloadBytes = 5;
                break;
            case (byte)StreamEventKind.Meld:
                if (window < 3)
                {
                    error = SubFrameError.Truncated;
                    requiredBytes = 3;
                    return false;
                }

                payloadBytes = 4 + (body[2] * 2);
                break;
            case (byte)StreamEventKind.RequestOpened:
                payloadBytes = 20;
                break;
            case (byte)StreamEventKind.RequestClosed:
            {
                if (window < 11)
                {
                    error = SubFrameError.Truncated;
                    requiredBytes = 11;
                    return false;
                }

                ushort answerLength = BinaryPrimitives.ReadUInt16LittleEndian(body.Slice(9, 2));
                if (answerLength != 0 && answerLength != 5)
                {
                    error = SubFrameError.BadAnswerLength;
                    return false;
                }

                payloadBytes = 11 + answerLength;
                break;
            }

            case (byte)StreamEventKind.RoundEnded:
                payloadBytes = 19;
                break;
            case (byte)StreamEventKind.GameEnded:
                if (window < 21)
                {
                    error = SubFrameError.Truncated;
                    requiredBytes = 21;
                    return false;
                }

                payloadBytes = 21 + body[20];
                break;
            case (byte)StreamEventKind.SeatStateChanged:
                payloadBytes = 2;
                break;
            case (byte)StreamEventKind.HorseRevealed:
                payloadBytes = 3;
                break;
            case (byte)StreamEventKind.HandCount:
                payloadBytes = 2;
                break;
            default:
                // IsSupported 已排除全部未知类型；枚举新增种类时必须在此补长度，勿落到这里。
                error = SubFrameError.Unsupported;
                return false;
        }

        if (window < payloadBytes)
        {
            error = SubFrameError.Truncated;
            requiredBytes = payloadBytes;
            return false;
        }

        consumed = 1 + payloadBytes;
        payload = data.Slice(offset + 1, payloadBytes);
        return true;
    }
}
