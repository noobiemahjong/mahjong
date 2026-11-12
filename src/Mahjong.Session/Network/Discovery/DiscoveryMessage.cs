using System.Buffers.Binary;
using System.Net;
using System.Text;
using System.Text.Unicode;

namespace Mahjong.Session.Network.Discovery;

/// <summary>
/// 发现报文的编解码：请求与应答的字节布局、整帧校验，以及应答到 <see cref="RoomCandidate"/> 的映射。
/// 解析失败返回 false 与 null，由调用方整帧丢弃，不抛异常；写入侧的参数错误抛 <see cref="ArgumentException"/>（含 <see cref="ArgumentNullException"/>）或 <see cref="ArgumentOutOfRangeException"/>。
/// </summary>
internal static class DiscoveryMessage
{
    /// <summary>发现报文自身的版本，固定 2，与 <c>ProtocolVersion.Value</c> 无关；版本字节不符（含 v1）的请求与应答整帧丢弃。</summary>
    internal const byte Version = 2;

    /// <summary>请求的固定长度：魔数 4 + 版本 1 + nonce 4。</summary>
    internal const int RequestLength = 9;

    /// <summary>内容哈希长度（字节）。</summary>
    internal const int ContentHashLength = 32;

    /// <summary>roomId 的固定长度（字节）：房间身份原文，不透明，按字节透传。</summary>
    internal const int RoomIdLength = 16;

    /// <summary>roomCode 的固定长度（字节）。</summary>
    internal const int RoomCodeLength = 6;

    /// <summary>房间名与房主名的 UTF-8 字节上界。</summary>
    internal const int NameByteLimit = 255;

    /// <summary>应答尾部固定段：roomCode 6 + players 1 + maxPlayers 1 + gamePort 2 + 两个版本 4 + contentHash 32 + roomId 16 + tickRate 1 + flags 1。</summary>
    private const int ResponseTailLength = 64;

    /// <summary>最短应答：两个名字都为空。</summary>
    private const int MinimalResponseLength = RequestLength + 2 + ResponseTailLength;

    /// <summary>flags 只使用低两位。</summary>
    private const byte FlagsMask = 0x03;

    /// <summary>bit0：房间有密码。</summary>
    private const byte PasswordFlag = 0x01;

    /// <summary>bit1：房间在对局中。</summary>
    private const byte PlayingFlag = 0x02;

    /// <summary>魔数 <c>MJDP</c>。</summary>
    private static ReadOnlySpan<byte> Magic => "MJDP"u8;

    /// <summary>编码一帧发现请求：MJDP + 版本 1 + nonce 小端 u32，共 9 字节。</summary>
    /// <param name="nonce">本轮请求的随机数；由调用方每轮生成一次，发现层不产生随机数。</param>
    /// <returns>9 字节请求，每次调用返回新数组。</returns>
    internal static byte[] EncodeRequest(uint nonce)
    {
        byte[] buffer = new byte[RequestLength];
        Magic.CopyTo(buffer);
        buffer[4] = Version;
        BinaryPrimitives.WriteUInt32LittleEndian(buffer.AsSpan(5, 4), nonce);
        return buffer;
    }

    /// <summary>解析一帧发现请求：长度必须正好 9 字节，魔数与版本必须匹配。</summary>
    /// <param name="payload">收到的数据报字节，可以长于 9 字节。</param>
    /// <param name="nonce">成功时是请求里的 nonce；失败时为 0。</param>
    /// <returns>通过全部校验返回 true；长度、魔数或版本不符返回 false，调用方整帧丢弃。</returns>
    internal static bool TryParseRequest(ReadOnlySpan<byte> payload, out uint nonce)
    {
        nonce = 0;
        if (payload.Length != RequestLength || !HasMagic(payload) || payload[4] != Version)
        {
            return false;
        }

        nonce = BinaryPrimitives.ReadUInt32LittleEndian(payload.Slice(5, 4));
        return true;
    }

    /// <summary>编码一帧发现应答：15 个字段按报文表顺序，名字带 u8 长度前缀。</summary>
    /// <param name="nonce">请求里回显的 nonce，原值写入。</param>
    /// <param name="advertisement">房间公布面；一次应答内会读取多次，实现须返回同帧稳定快照。</param>
    /// <returns>应答字节，最长 <see cref="DiscoveryLimits.MaxResponseBytes"/>。</returns>
    /// <exception cref="ArgumentNullException"><paramref name="advertisement"/> 为 null。</exception>
    /// <exception cref="ArgumentException">名字的 UTF-8 超过 255 字节、<c>players</c> 大于 <c>maxPlayers</c>，或内容哈希不是 32 字节、roomId 不是 16 字节。</exception>
    /// <exception cref="ArgumentOutOfRangeException"><c>tickRate</c> 为 0，或房间码既不是空串也不是 6 个 0x20-0x7E 的可见 ASCII 字符。</exception>
    internal static byte[] EncodeResponse(uint nonce, IRoomAdvertisement advertisement)
    {
        ValidateAdvertisement(advertisement);

        byte[] roomName = Encoding.UTF8.GetBytes(advertisement.RoomName);
        byte[] hostName = Encoding.UTF8.GetBytes(advertisement.HostName);
        byte[] roomCode = EncodeRoomCode(advertisement.RoomCode, nameof(advertisement));

        int total = RequestLength + 1 + roomName.Length + 1 + hostName.Length + ResponseTailLength;
        byte[] buffer = new byte[total];
        Magic.CopyTo(buffer);
        buffer[4] = Version;
        BinaryPrimitives.WriteUInt32LittleEndian(buffer.AsSpan(5, 4), nonce);

        int offset = RequestLength;
        buffer[offset++] = (byte)roomName.Length;
        roomName.CopyTo(buffer.AsSpan(offset));
        offset += roomName.Length;
        buffer[offset++] = (byte)hostName.Length;
        hostName.CopyTo(buffer.AsSpan(offset));
        offset += hostName.Length;
        roomCode.CopyTo(buffer.AsSpan(offset));
        offset += RoomCodeLength;
        buffer[offset++] = advertisement.Players;
        buffer[offset++] = advertisement.MaxPlayers;
        BinaryPrimitives.WriteUInt16LittleEndian(buffer.AsSpan(offset, 2), advertisement.GamePort);
        offset += 2;
        BinaryPrimitives.WriteUInt16LittleEndian(buffer.AsSpan(offset, 2), advertisement.ProtocolVersion);
        offset += 2;
        BinaryPrimitives.WriteUInt16LittleEndian(buffer.AsSpan(offset, 2), advertisement.RulesVersion);
        offset += 2;
        advertisement.ContentHash.Span.CopyTo(buffer.AsSpan(offset));
        offset += ContentHashLength;
        advertisement.RoomId.Span.CopyTo(buffer.AsSpan(offset));
        offset += RoomIdLength;
        buffer[offset++] = advertisement.TickRate;

        byte flags = 0;
        if (advertisement.HasPassword)
        {
            flags |= PasswordFlag;
        }

        if (advertisement.IsPlaying)
        {
            flags |= PlayingFlag;
        }

        buffer[offset] = flags;
        return buffer;
    }

    /// <summary>
    /// 解析一帧发现应答并直接构造候选：长度必须等于按字段推算值，魔数、版本、名字长度、UTF-8、房间码字符集与 flags 高位逐一校验；roomId 按 16 字节原样透传。
    /// 版本门控在解析时完成，<paramref name="expectedContentHash"/> 是本地内容哈希。
    /// </summary>
    /// <param name="payload">收到的数据报字节。</param>
    /// <param name="from">发送方端点，写入候选。</param>
    /// <param name="lastSeenTimestamp">调用方 <c>TimeProvider.GetTimestamp()</c> 的读数，写入候选。</param>
    /// <param name="expectedContentHash">本地内容哈希，用于内容门控；不等长按不兼容处理。</param>
    /// <param name="nonce">成功时是回显的 nonce，供调用方按来源端点去重；失败时为 0。</param>
    /// <param name="candidate">成功时是与应答字段一致的候选；失败时为 null。</param>
    /// <returns>通过全部校验返回 true；任一字段不合规返回 false，调用方整帧丢弃。</returns>
    /// <exception cref="ArgumentNullException"><paramref name="from"/> 为 null。</exception>
    internal static bool TryParseResponse(
        ReadOnlySpan<byte> payload,
        IPEndPoint from,
        long lastSeenTimestamp,
        ReadOnlySpan<byte> expectedContentHash,
        out uint nonce,
        out RoomCandidate? candidate)
    {
        ArgumentNullException.ThrowIfNull(from);
        nonce = 0;
        candidate = null;

        if (payload.Length < MinimalResponseLength || !HasMagic(payload) || payload[4] != Version)
        {
            return false;
        }

        nonce = BinaryPrimitives.ReadUInt32LittleEndian(payload.Slice(5, 4));
        int offset = RequestLength;

        int roomNameLength = payload[offset++];
        if (roomNameLength > payload.Length - offset - ResponseTailLength)
        {
            return false;
        }

        ReadOnlySpan<byte> roomNameBytes = payload.Slice(offset, roomNameLength);
        if (!Utf8.IsValid(roomNameBytes))
        {
            return false;
        }

        offset += roomNameLength;

        int hostNameLength = payload[offset++];
        if (hostNameLength > payload.Length - offset - ResponseTailLength)
        {
            return false;
        }

        ReadOnlySpan<byte> hostNameBytes = payload.Slice(offset, hostNameLength);
        if (!Utf8.IsValid(hostNameBytes))
        {
            return false;
        }

        offset += hostNameLength;

        if (payload.Length - offset != ResponseTailLength)
        {
            return false;
        }

        string roomCode = DecodeRoomCode(payload.Slice(offset, RoomCodeLength), out bool roomCodeValid);
        if (!roomCodeValid)
        {
            return false;
        }

        offset += RoomCodeLength;
        byte players = payload[offset++];
        byte maxPlayers = payload[offset++];
        ushort gamePort = BinaryPrimitives.ReadUInt16LittleEndian(payload.Slice(offset, 2));
        offset += 2;
        ushort protocolVersion = BinaryPrimitives.ReadUInt16LittleEndian(payload.Slice(offset, 2));
        offset += 2;
        ushort rulesVersion = BinaryPrimitives.ReadUInt16LittleEndian(payload.Slice(offset, 2));
        offset += 2;
        byte[] contentHash = payload.Slice(offset, ContentHashLength).ToArray();
        offset += ContentHashLength;
        byte[] roomId = payload.Slice(offset, RoomIdLength).ToArray();
        offset += RoomIdLength;
        byte tickRate = payload[offset++];
        byte flags = payload[offset];

        if ((flags & ~FlagsMask) != 0)
        {
            return false;
        }

        string reasonKey = RoomCompatibility.Evaluate(protocolVersion, rulesVersion, contentHash, expectedContentHash);
        candidate = new RoomCandidate(
            from,
            roomCode,
            Encoding.UTF8.GetString(roomNameBytes),
            Encoding.UTF8.GetString(hostNameBytes),
            players,
            maxPlayers,
            gamePort,
            protocolVersion,
            rulesVersion,
            contentHash,
            tickRate,
            (flags & PasswordFlag) != 0,
            (flags & PlayingFlag) != 0,
            reasonKey.Length == 0,
            reasonKey,
            lastSeenTimestamp)
        {
            RoomId = roomId,
            EndPoints = new[] { from },
        };
        return true;
    }

    /// <summary>判断数据报是否以 <c>MJDP</c> 开头。</summary>
    private static bool HasMagic(ReadOnlySpan<byte> payload) =>
        payload.Length >= Magic.Length && payload.Slice(0, Magic.Length).SequenceEqual(Magic);

    /// <summary>
    /// 校验一份房间公布面是否可以写进应答：名字可编码且不超过 255 字节、房间码合法、players 不超过 maxPlayers、tickRate 非 0、内容哈希 32 字节、roomId 16 字节。
    /// 供启动入口在监听前一次性校验，避免与编码路径各写一套规则。
    /// </summary>
    /// <param name="advertisement">待校验的房间公布面。</param>
    /// <exception cref="ArgumentNullException"><paramref name="advertisement"/> 为 null。</exception>
    /// <exception cref="ArgumentException">名字为 null 或 UTF-8 超过 255 字节、players 大于 maxPlayers，或内容哈希不是 32 字节、roomId 不是 16 字节。</exception>
    /// <exception cref="ArgumentOutOfRangeException">tickRate 为 0，或房间码既不是空串也不是 6 个 0x20-0x7E 的可见 ASCII 字符。</exception>
    internal static void ValidateAdvertisement(IRoomAdvertisement advertisement)
    {
        ArgumentNullException.ThrowIfNull(advertisement);

        if (advertisement.TickRate == 0)
        {
            throw new ArgumentOutOfRangeException(nameof(advertisement), advertisement.TickRate, "tickRate 必须落在 1-255。");
        }

        if (advertisement.Players > advertisement.MaxPlayers)
        {
            throw new ArgumentException("players 不得超过 maxPlayers。", nameof(advertisement));
        }

        if (advertisement.ContentHash.Length != ContentHashLength)
        {
            throw new ArgumentException($"contentHash 必须是 {ContentHashLength} 字节。", nameof(advertisement));
        }

        if (advertisement.RoomId.Length != RoomIdLength)
        {
            throw new ArgumentException($"roomId 必须是 {RoomIdLength} 字节。", nameof(advertisement));
        }

        ValidateName(advertisement.RoomName, nameof(advertisement));
        ValidateName(advertisement.HostName, nameof(advertisement));
        ValidateRoomCode(advertisement.RoomCode, nameof(advertisement));
    }

    /// <summary>检查名字非 null 且 UTF-8 不超过 255 字节。</summary>
    private static void ValidateName(string? name, string parameterName)
    {
        if (name is null)
        {
            throw new ArgumentException("房间名与房主名不能为 null。", parameterName);
        }

        if (Encoding.UTF8.GetByteCount(name) > NameByteLimit)
        {
            throw new ArgumentException($"名字的 UTF-8 长度不得超过 {NameByteLimit} 字节。", parameterName);
        }
    }

    /// <summary>把房间码编成 6 字节：空串写 6 个 0，非空须是 6 个可见 ASCII 字符。</summary>
    private static byte[] EncodeRoomCode(string? roomCode, string parameterName)
    {
        ValidateRoomCode(roomCode, parameterName);
        byte[] bytes = new byte[RoomCodeLength];
        if (roomCode!.Length == 0)
        {
            return bytes;
        }

        for (int index = 0; index < RoomCodeLength; index++)
        {
            bytes[index] = (byte)roomCode[index];
        }

        return bytes;
    }

    /// <summary>检查房间码为空串或 6 个 0x20-0x7E 的可见 ASCII 字符。</summary>
    private static void ValidateRoomCode(string? roomCode, string parameterName)
    {
        if (roomCode is null)
        {
            throw new ArgumentException("房间码不能为 null；单房用空串。", parameterName);
        }

        if (roomCode.Length == 0)
        {
            return;
        }

        if (roomCode.Length != RoomCodeLength)
        {
            throw new ArgumentOutOfRangeException(parameterName, roomCode, "房间码须为 6 个 0x20-0x7E 的可见 ASCII 字符。");
        }

        for (int index = 0; index < RoomCodeLength; index++)
        {
            char character = roomCode[index];
            if (character is < (char)0x20 or > (char)0x7E)
            {
                throw new ArgumentOutOfRangeException(parameterName, roomCode, "房间码须为 6 个 0x20-0x7E 的可见 ASCII 字符。");
            }
        }
    }

    /// <summary>把 6 字节房间码解成字符串：全 0 是空串，否则每个字节须落在 0x20-0x7E。</summary>
    private static string DecodeRoomCode(ReadOnlySpan<byte> roomCodeBytes, out bool valid)
    {
        bool allZero = true;
        for (int index = 0; index < roomCodeBytes.Length; index++)
        {
            if (roomCodeBytes[index] != 0)
            {
                allZero = false;
                break;
            }
        }

        if (allZero)
        {
            valid = true;
            return "";
        }

        for (int index = 0; index < roomCodeBytes.Length; index++)
        {
            byte value = roomCodeBytes[index];
            if (value is < 0x20 or > 0x7E)
            {
                valid = false;
                return "";
            }
        }

        valid = true;
        return Encoding.ASCII.GetString(roomCodeBytes);
    }
}
