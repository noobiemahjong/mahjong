using System.Buffers.Binary;
using System.Text;
using System.Text.Unicode;

namespace Mahjong.Core.Protocol;

/// <summary>
/// 握手帧编解码：读侧解析 Hello/Resume 的 payload，写侧输出带长度前缀与 type 的完整 Welcome/Reject 帧。
/// 字段序与宽度只照 protocol §2/§4；版本、内容哈希与 token 的业务比对归宿主，这里只判布局、UTF-8 与 role 取值。
/// </summary>
public static class HandshakeCodec
{
    /// <summary>token 固定字节数。</summary>
    public const int PlayerTokenBytes = 32;

    /// <summary>内容哈希固定字节数。</summary>
    public const int ContentHashBytes = 32;

    /// <summary>Resume payload 固定字节数：token 32B + <c>lastAckSeq i64</c>。</summary>
    public const int ResumePayloadBytes = PlayerTokenBytes + sizeof(long);

    /// <summary>Hello payload 的最小字节数：定长字段 + 三个零长字符串。</summary>
    public const int MinHelloPayloadBytes =
        (2 * sizeof(ushort)) + ContentHashBytes + PlayerTokenBytes + 1 + 1 + 1 + sizeof(ushort) + sizeof(ushort) + VoiceGenderBytes;

    private const int AvatarIdBytes = sizeof(ushort);
    private const int VoiceGenderBytes = 1;
    private const int HelloTailBytes = AvatarIdBytes + VoiceGenderBytes;

    /// <summary>
    /// 解析 Hello 的 payload。字段序：<c>protocolVersion u16, rulesVersion u16, contentHash 32B, playerToken 32B,
    /// role u8, roomCodeLen u8 + UTF8, passwordLen u8 + UTF8, nameLen u16 + UTF8, avatarId u16, voiceGender u8</c>。
    /// 长度不足或多余、role 不在 0/1、voiceGender 不在 0/1、UTF-8 非法都返回 false。
    /// </summary>
    /// <param name="payload">帧 payload。</param>
    /// <param name="hello">成功时为解码结果，哈希与 token 是 32 字节副本。</param>
    /// <returns>布局合法返回 true。</returns>
    public static bool TryReadHello(ReadOnlySpan<byte> payload, out HelloMessage hello)
    {
        hello = default;
        if (payload.Length < MinHelloPayloadBytes)
        {
            return false;
        }

        int offset = 0;
        ushort protocolVersion = BinaryPrimitives.ReadUInt16LittleEndian(payload[offset..]);
        offset += sizeof(ushort);
        ushort rulesVersion = BinaryPrimitives.ReadUInt16LittleEndian(payload[offset..]);
        offset += sizeof(ushort);
        byte[] contentHash = payload.Slice(offset, ContentHashBytes).ToArray();
        offset += ContentHashBytes;
        byte[] playerToken = payload.Slice(offset, PlayerTokenBytes).ToArray();
        offset += PlayerTokenBytes;

        byte role = payload[offset++];
        if (role != HandshakeRoles.Player && role != HandshakeRoles.Spectator)
        {
            return false;
        }

        if (!TryReadUtf8(payload, ref offset, 1, HelloTailBytes, out string roomCode)
            || !TryReadUtf8(payload, ref offset, 1, HelloTailBytes, out string password)
            || !TryReadUtf8(payload, ref offset, sizeof(ushort), HelloTailBytes, out string name))
        {
            return false;
        }

        if (payload.Length - offset != HelloTailBytes)
        {
            return false;
        }

        ushort avatarId = BinaryPrimitives.ReadUInt16LittleEndian(payload[offset..]);
        byte voiceGender = payload[offset + AvatarIdBytes];
        if (voiceGender is not (VoiceGenders.Female or VoiceGenders.Male))
        {
            return false;
        }

        hello = new HelloMessage(
            protocolVersion,
            rulesVersion,
            contentHash,
            playerToken,
            role,
            roomCode,
            password,
            name,
            avatarId,
            voiceGender);
        return true;
    }

    /// <summary>解析 Resume 的 payload（<c>playerToken 32B, lastAckSeq i64</c>）；长度必须恰好 40 字节。</summary>
    /// <param name="payload">帧 payload。</param>
    /// <param name="resume">成功时为解码结果，token 是 32 字节副本。</param>
    /// <returns>长度合法返回 true。</returns>
    public static bool TryReadResume(ReadOnlySpan<byte> payload, out ResumeMessage resume)
    {
        if (payload.Length != ResumePayloadBytes)
        {
            resume = default;
            return false;
        }

        resume = new ResumeMessage(
            payload[..PlayerTokenBytes].ToArray(),
            BinaryPrimitives.ReadInt64LittleEndian(payload[PlayerTokenBytes..]));
        return true;
    }

    /// <summary>
    /// 写出完整 Welcome 帧。<c>roomCode</c> 的 UTF-8 长度须 ≤ 255，settings 条目数与键值 UTF-8 长度须 ≤ 65535。
    /// </summary>
    /// <param name="destination">目标缓冲区，从长度前缀开始写。</param>
    /// <param name="welcome">Welcome 字段；token 必须恰好 32 字节。</param>
    /// <returns>写出的整帧字节数。</returns>
    /// <exception cref="ArgumentException">
    /// token 不是 32 字节、<c>RoomCode</c>/<c>Settings</c> 为 null、roomCode 超过 255 字节、条目数或键值超过 65535 字节、
    /// payload 超过 <see cref="FrameCodec.MaxPayloadBytes"/>，或 <paramref name="destination"/> 不足。
    /// </exception>
    public static int WriteWelcome(Span<byte> destination, in WelcomeMessage welcome)
    {
        if (welcome.PlayerToken is null || welcome.PlayerToken.Length != PlayerTokenBytes)
        {
            throw new ArgumentException($"playerToken 必须恰好 {PlayerTokenBytes} 字节。", nameof(welcome));
        }

        if (welcome.RoomCode is null || welcome.Settings is null)
        {
            throw new ArgumentException("roomCode 与 settings 不可为 null。", nameof(welcome));
        }

        int roomCodeBytes = Encoding.UTF8.GetByteCount(welcome.RoomCode);
        if (roomCodeBytes > byte.MaxValue)
        {
            throw new ArgumentException($"roomCode 的 UTF-8 长度 {roomCodeBytes} 超过 255 字节。", nameof(welcome));
        }

        if (welcome.Settings.Count > ushort.MaxValue)
        {
            throw new ArgumentException($"settings 条目数 {welcome.Settings.Count} 超过 65535。", nameof(welcome));
        }

        long payloadLength = 1L + PlayerTokenBytes + 1 + roomCodeBytes + 1 + sizeof(ushort);
        foreach (WelcomeSetting setting in welcome.Settings)
        {
            payloadLength += sizeof(ushort) + Utf8Length(setting.Key, nameof(welcome))
                + sizeof(ushort) + Utf8Length(setting.Value, nameof(welcome));
        }

        if (payloadLength > FrameCodec.MaxPayloadBytes)
        {
            throw new ArgumentException($"Welcome payload 长度 {payloadLength} 超过帧上限。", nameof(welcome));
        }

        int offset = FrameCodec.WriteHeader(destination, FrameTypes.Welcome, (int)payloadLength);
        destination[offset++] = welcome.SelfSeat;
        welcome.PlayerToken.CopyTo(destination[offset..]);
        offset += PlayerTokenBytes;
        destination[offset++] = (byte)roomCodeBytes;
        Encoding.UTF8.GetBytes(welcome.RoomCode, destination[offset..]);
        offset += roomCodeBytes;
        destination[offset++] = welcome.TickRate;
        BinaryPrimitives.WriteUInt16LittleEndian(destination[offset..], (ushort)welcome.Settings.Count);
        offset += sizeof(ushort);
        foreach (WelcomeSetting setting in welcome.Settings)
        {
            int keyBytes = Encoding.UTF8.GetByteCount(setting.Key);
            BinaryPrimitives.WriteUInt16LittleEndian(destination[offset..], (ushort)keyBytes);
            offset += sizeof(ushort);
            Encoding.UTF8.GetBytes(setting.Key, destination[offset..]);
            offset += keyBytes;
            int valueBytes = Encoding.UTF8.GetByteCount(setting.Value);
            BinaryPrimitives.WriteUInt16LittleEndian(destination[offset..], (ushort)valueBytes);
            offset += sizeof(ushort);
            Encoding.UTF8.GetBytes(setting.Value, destination[offset..]);
            offset += valueBytes;
        }

        return offset;
    }

    /// <summary>写出完整 Reject 帧（<c>reason u8</c>）；reason 取值见 <see cref="RejectReasons"/>。</summary>
    /// <param name="destination">目标缓冲区，从长度前缀开始写。</param>
    /// <param name="reason">拒绝原因。</param>
    /// <returns>写出的整帧字节数（6）。</returns>
    /// <exception cref="ArgumentException"><paramref name="destination"/> 不足 6 字节。</exception>
    public static int WriteReject(Span<byte> destination, byte reason)
    {
        int offset = FrameCodec.WriteHeader(destination, FrameTypes.Reject, 1);
        destination[offset] = reason;
        return offset + 1;
    }

    /// <summary>
    /// 写出完整 Hello 帧，与 <see cref="TryReadHello"/> 互逆。<c>roomCode</c>/<c>password</c> 的 UTF-8 长度须 ≤ 255，
    /// <c>name</c> 须 ≤ 65535；role 只能是 0/1。
    /// </summary>
    /// <param name="destination">目标缓冲区，从长度前缀开始写。</param>
    /// <param name="hello">Hello 字段；contentHash 与 playerToken 必须恰好 32 字节。</param>
    /// <returns>写出的整帧字节数。</returns>
    /// <exception cref="ArgumentException">
    /// contentHash/playerToken 不是 32 字节、<c>RoomCode</c>/<c>Password</c>/<c>Name</c> 为 null，
    /// 或 <paramref name="destination"/> 不足。
    /// </exception>
    /// <exception cref="ArgumentOutOfRangeException">
    /// role 不在 0/1、roomCode/password 超过 255 字节、name 超过 65535 字节，或 payload 超过帧上限。
    /// </exception>
    public static int WriteHello(Span<byte> destination, in HelloMessage hello)
    {
        if (hello.ContentHash is null || hello.ContentHash.Length != ContentHashBytes)
        {
            throw new ArgumentException($"contentHash 必须恰好 {ContentHashBytes} 字节。", nameof(hello));
        }

        if (hello.PlayerToken is null || hello.PlayerToken.Length != PlayerTokenBytes)
        {
            throw new ArgumentException($"playerToken 必须恰好 {PlayerTokenBytes} 字节。", nameof(hello));
        }

        if (hello.RoomCode is null || hello.Password is null || hello.Name is null)
        {
            throw new ArgumentException("roomCode、password 与 name 不可为 null。", nameof(hello));
        }

        if (hello.Role != HandshakeRoles.Player && hello.Role != HandshakeRoles.Spectator)
        {
            throw new ArgumentOutOfRangeException(nameof(hello), hello.Role, "role 只能是 0（玩家）或 1（观战）。");
        }

        if (hello.VoiceGender is not (VoiceGenders.Female or VoiceGenders.Male))
        {
            throw new ArgumentOutOfRangeException(nameof(hello), hello.VoiceGender, "voiceGender 只能是 0（女声）或 1（男声）。");
        }

        int roomCodeBytes = Encoding.UTF8.GetByteCount(hello.RoomCode);
        if (roomCodeBytes > byte.MaxValue)
        {
            throw new ArgumentOutOfRangeException(nameof(hello), roomCodeBytes, $"roomCode 的 UTF-8 长度 {roomCodeBytes} 超过 255 字节。");
        }

        int passwordBytes = Encoding.UTF8.GetByteCount(hello.Password);
        if (passwordBytes > byte.MaxValue)
        {
            throw new ArgumentOutOfRangeException(nameof(hello), passwordBytes, $"password 的 UTF-8 长度 {passwordBytes} 超过 255 字节。");
        }

        int nameBytes = Encoding.UTF8.GetByteCount(hello.Name);
        if (nameBytes > ushort.MaxValue)
        {
            throw new ArgumentOutOfRangeException(nameof(hello), nameBytes, $"name 的 UTF-8 长度 {nameBytes} 超过 65535 字节。");
        }

        long payloadLength = (2 * sizeof(ushort)) + ContentHashBytes + PlayerTokenBytes + 1
            + 1 + roomCodeBytes + 1 + passwordBytes + sizeof(ushort) + nameBytes + HelloTailBytes;
        if (payloadLength > FrameCodec.MaxPayloadBytes)
        {
            throw new ArgumentOutOfRangeException(nameof(hello), payloadLength, "Hello payload 超过 64KB 帧上限。");
        }

        int offset = FrameCodec.WriteHeader(destination, FrameTypes.Hello, (int)payloadLength);
        BinaryPrimitives.WriteUInt16LittleEndian(destination[offset..], hello.ProtocolVersion);
        offset += sizeof(ushort);
        BinaryPrimitives.WriteUInt16LittleEndian(destination[offset..], hello.RulesVersion);
        offset += sizeof(ushort);
        hello.ContentHash.CopyTo(destination[offset..]);
        offset += ContentHashBytes;
        hello.PlayerToken.CopyTo(destination[offset..]);
        offset += PlayerTokenBytes;
        destination[offset++] = hello.Role;
        destination[offset++] = (byte)roomCodeBytes;
        Encoding.UTF8.GetBytes(hello.RoomCode, destination[offset..]);
        offset += roomCodeBytes;
        destination[offset++] = (byte)passwordBytes;
        Encoding.UTF8.GetBytes(hello.Password, destination[offset..]);
        offset += passwordBytes;
        BinaryPrimitives.WriteUInt16LittleEndian(destination[offset..], (ushort)nameBytes);
        offset += sizeof(ushort);
        Encoding.UTF8.GetBytes(hello.Name, destination[offset..]);
        offset += nameBytes;
        BinaryPrimitives.WriteUInt16LittleEndian(destination[offset..], hello.AvatarId);
        offset += AvatarIdBytes;
        destination[offset++] = hello.VoiceGender;
        return offset;
    }

    /// <summary>写出完整 Resume 帧（<c>playerToken 32B, lastAckSeq i64</c>），与 <see cref="TryReadResume"/> 互逆。</summary>
    /// <param name="destination">目标缓冲区，从长度前缀开始写。</param>
    /// <param name="resume">Resume 字段；token 必须恰好 32 字节。</param>
    /// <returns>写出的整帧字节数（45）。</returns>
    /// <exception cref="ArgumentException">token 不是 32 字节，或 <paramref name="destination"/> 不足。</exception>
    public static int WriteResume(Span<byte> destination, in ResumeMessage resume)
    {
        if (resume.PlayerToken is null || resume.PlayerToken.Length != PlayerTokenBytes)
        {
            throw new ArgumentException($"playerToken 必须恰好 {PlayerTokenBytes} 字节。", nameof(resume));
        }

        int offset = FrameCodec.WriteHeader(destination, FrameTypes.Resume, ResumePayloadBytes);
        resume.PlayerToken.CopyTo(destination[offset..]);
        offset += PlayerTokenBytes;
        BinaryPrimitives.WriteInt64LittleEndian(destination[offset..], resume.LastAckSeq);
        return offset + sizeof(long);
    }

    /// <summary>读一个长度前缀 + UTF-8 字段，并为其后的定长尾段保留 <paramref name="reservedTailBytes"/> 字节。</summary>
    private static bool TryReadUtf8(
        ReadOnlySpan<byte> payload,
        ref int offset,
        int lengthBytes,
        int reservedTailBytes,
        out string value)
    {
        value = string.Empty;
        if (payload.Length - offset < lengthBytes)
        {
            return false;
        }

        int length = lengthBytes == 1
            ? payload[offset]
            : BinaryPrimitives.ReadUInt16LittleEndian(payload[offset..]);
        offset += lengthBytes;

        if (length > payload.Length - offset - reservedTailBytes)
        {
            return false;
        }

        ReadOnlySpan<byte> bytes = payload.Slice(offset, length);
        if (!Utf8.IsValid(bytes))
        {
            return false;
        }

        offset += length;
        value = Encoding.UTF8.GetString(bytes);
        return true;
    }

    /// <summary>取字符串 UTF-8 字节数；null 与超过 65535 字节都按参数非法抛出。</summary>
    private static int Utf8Length(string text, string paramName)
    {
        if (text is null)
        {
            throw new ArgumentException("settings 键值不可为 null。", paramName);
        }

        int bytes = Encoding.UTF8.GetByteCount(text);
        if (bytes > ushort.MaxValue)
        {
            throw new ArgumentException($"settings 键值 UTF-8 长度 {bytes} 超过 65535 字节。", paramName);
        }

        return bytes;
    }
}
