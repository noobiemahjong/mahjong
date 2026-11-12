using System.Buffers.Binary;

namespace Mahjong.Core.Protocol;

/// <summary>
/// Sync 帧编码器：<c>[u32 length][0x21][kind u8][payload]</c>。只做布局，kind 与 payload 的对应关系见
/// <see cref="SyncKinds"/>；Pong 是无 payload 的独立帧。
/// </summary>
public static class SyncEncoder
{
    /// <summary>Sync 的 kind 字节数。</summary>
    public const int KindBytes = 1;

    /// <summary>写出完整 Sync 帧。</summary>
    /// <param name="destination">目标缓冲区，从长度前缀开始写。</param>
    /// <param name="kind">kind 取值见 <see cref="SyncKinds"/>。</param>
    /// <param name="payload">kind 对应的 payload，可空。</param>
    /// <returns>写出的整帧字节数。</returns>
    /// <exception cref="ArgumentOutOfRangeException">payload 超过帧上限。</exception>
    /// <exception cref="ArgumentException"><paramref name="destination"/> 不足以容纳整帧。</exception>
    public static int Write(Span<byte> destination, byte kind, ReadOnlySpan<byte> payload)
    {
        if (payload.Length > FrameCodec.MaxPayloadBytes - KindBytes)
        {
            throw new ArgumentOutOfRangeException(nameof(payload), payload.Length, "Sync payload 超过帧上限。");
        }

        int offset = FrameCodec.WriteHeader(destination, FrameTypes.Sync, KindBytes + payload.Length);
        destination[offset++] = kind;
        payload.CopyTo(destination[offset..]);
        return offset + payload.Length;
    }

    /// <summary>写出完整 Pong 帧（type 0x41，无 payload）。</summary>
    /// <param name="destination">目标缓冲区，从长度前缀开始写。</param>
    /// <returns>写出的整帧字节数（5）。</returns>
    /// <exception cref="ArgumentException"><paramref name="destination"/> 不足 5 字节。</exception>
    public static int WritePong(Span<byte> destination) =>
        FrameCodec.WriteFrame(destination, FrameTypes.Pong, ReadOnlySpan<byte>.Empty);
}
