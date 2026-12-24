using System.Buffers.Binary;
using System.Text;
using System.Text.Unicode;

namespace Mahjong.Core.Protocol;

/// <summary>
/// <see cref="SyncKinds.SeatProfiles"/>（kind 5）载荷编解码：固定 4 座，
/// 每座依次为 <c>occupied u8, isBot u8, avatarId u16, voiceGender u8, nameLen u16 + UTF8 name</c>。
/// </summary>
public static class SeatProfilesCodec
{
    /// <summary>固定座位数。</summary>
    public const int SeatCount = 4;

    /// <summary>单座定长头字节数：<c>occupied(1) + isBot(1) + avatarId(2) + voiceGender(1) + nameLen(2)</c>。</summary>
    public const int EntryHeaderBytes = 1 + 1 + sizeof(ushort) + 1 + sizeof(ushort);

    /// <summary>计算 4 座档案载荷字节数（不含 Sync kind 字节）。</summary>
    public static int MeasurePayloadBytes(ReadOnlySpan<SeatProfileEntry> entries)
    {
        if (entries.Length != SeatCount)
        {
            throw new ArgumentException($"座位档案必须恰好 {SeatCount} 项。", nameof(entries));
        }

        int total = 0;
        for (int seat = 0; seat < SeatCount; seat++)
        {
            string name = entries[seat].Name ?? string.Empty;
            int nameBytes = Encoding.UTF8.GetByteCount(name);
            if (nameBytes > ushort.MaxValue)
            {
                throw new ArgumentException($"昵称 UTF-8 长度 {nameBytes} 超过 65535 字节。", nameof(entries));
            }

            total += EntryHeaderBytes + nameBytes;
        }

        return total;
    }

    /// <summary>写出 4 座档案载荷（不含 Sync kind 字节）。</summary>
    public static int WritePayload(Span<byte> destination, ReadOnlySpan<SeatProfileEntry> entries)
    {
        int required = MeasurePayloadBytes(entries);
        if (destination.Length < required)
        {
            throw new ArgumentException($"目标缓冲区不足：需要 {required} 字节，实际 {destination.Length} 字节。", nameof(destination));
        }

        int offset = 0;
        for (int seat = 0; seat < SeatCount; seat++)
        {
            SeatProfileEntry entry = entries[seat];
            if (entry.VoiceGender is not (VoiceGenders.Female or VoiceGenders.Male))
            {
                throw new ArgumentOutOfRangeException(nameof(entries), entry.VoiceGender, "voiceGender 只能是 0（女声）或 1（男声）。");
            }

            string name = entry.Name ?? string.Empty;
            int nameBytes = Encoding.UTF8.GetByteCount(name);

            destination[offset++] = entry.Occupied ? (byte)1 : (byte)0;
            destination[offset++] = entry.IsBot ? (byte)1 : (byte)0;
            BinaryPrimitives.WriteUInt16LittleEndian(destination[offset..], entry.AvatarId);
            offset += sizeof(ushort);
            destination[offset++] = entry.VoiceGender;
            BinaryPrimitives.WriteUInt16LittleEndian(destination[offset..], (ushort)nameBytes);
            offset += sizeof(ushort);
            Encoding.UTF8.GetBytes(name, destination[offset..]);
            offset += nameBytes;
        }

        return offset;
    }

    /// <summary>解析 4 座档案载荷（不含 Sync kind 字节）；校验布尔域、语音性别、UTF-8 与无尾随字节。</summary>
    public static bool TryReadPayload(ReadOnlySpan<byte> payload, out SeatProfileEntry[] entries)
    {
        entries = new SeatProfileEntry[SeatCount];
        int offset = 0;
        for (int seat = 0; seat < SeatCount; seat++)
        {
            if (payload.Length - offset < EntryHeaderBytes)
            {
                entries = Array.Empty<SeatProfileEntry>();
                return false;
            }

            byte occupied = payload[offset++];
            byte isBot = payload[offset++];
            if (occupied > 1 || isBot > 1)
            {
                entries = Array.Empty<SeatProfileEntry>();
                return false;
            }

            ushort avatarId = BinaryPrimitives.ReadUInt16LittleEndian(payload[offset..]);
            offset += sizeof(ushort);
            byte voiceGender = payload[offset++];
            if (voiceGender is not (VoiceGenders.Female or VoiceGenders.Male))
            {
                entries = Array.Empty<SeatProfileEntry>();
                return false;
            }

            int nameLength = BinaryPrimitives.ReadUInt16LittleEndian(payload[offset..]);
            offset += sizeof(ushort);
            if (nameLength > payload.Length - offset)
            {
                entries = Array.Empty<SeatProfileEntry>();
                return false;
            }

            ReadOnlySpan<byte> nameBytes = payload.Slice(offset, nameLength);
            if (!Utf8.IsValid(nameBytes))
            {
                entries = Array.Empty<SeatProfileEntry>();
                return false;
            }

            offset += nameLength;
            entries[seat] = new SeatProfileEntry(
                occupied == 1,
                isBot == 1,
                avatarId,
                voiceGender,
                nameLength == 0 ? string.Empty : Encoding.UTF8.GetString(nameBytes));
        }

        if (offset != payload.Length)
        {
            entries = Array.Empty<SeatProfileEntry>();
            return false;
        }

        return true;
    }
}
