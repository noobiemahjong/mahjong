using System.Buffers.Binary;
using System.Text;

namespace Mahjong.Session.Replay;

/// <summary>
/// 回放层的小端读取原语：维护游标，按小端读固定宽度整数，按 UTF-8 + u16 前缀读字符串。
/// 读取越过可用字节统一抛 <see cref="ReplayFormatException"/>，分类为 <see cref="ReplayErrorKind.Truncated"/>。
/// 实例不跨线程共享。
/// </summary>
internal sealed class ReplayBinaryReader
{
    private readonly ReadOnlyMemory<byte> _buffer;

    /// <summary>创建读取器，游标从 0 开始。</summary>
    /// <param name="buffer">被读取的完整字节段；调用方持有底层内存。</param>
    internal ReplayBinaryReader(ReadOnlyMemory<byte> buffer)
    {
        _buffer = buffer;
    }

    /// <summary>当前游标，距 <see cref="ReadOnlyMemory{T}"/> 起点 0 基。</summary>
    internal int Position { get; private set; }

    /// <summary>可读段总字节数。</summary>
    internal int Length => _buffer.Length;

    /// <summary>游标之后剩余字节数。</summary>
    internal int Remaining => _buffer.Length - Position;

    /// <summary>游标是否已到段尾。</summary>
    internal bool End => Position >= _buffer.Length;

    /// <summary>读一个字节。</summary>
    /// <returns>字节值。</returns>
    /// <exception cref="ReplayFormatException">剩余字节不足。</exception>
    internal byte ReadByte()
    {
        Ensure(1);
        byte value = _buffer.Span[Position];
        Position++;
        return value;
    }

    /// <summary>读一个有符号字节。</summary>
    /// <returns>字节值。</returns>
    /// <exception cref="ReplayFormatException">剩余字节不足。</exception>
    internal sbyte ReadSByte() => unchecked((sbyte)ReadByte());

    /// <summary>读 u16 小端。</summary>
    /// <returns>取值。</returns>
    /// <exception cref="ReplayFormatException">剩余字节不足。</exception>
    internal ushort ReadUInt16()
    {
        Ensure(2);
        ushort value = BinaryPrimitives.ReadUInt16LittleEndian(_buffer.Span.Slice(Position, 2));
        Position += 2;
        return value;
    }

    /// <summary>读 u32 小端。</summary>
    /// <returns>取值。</returns>
    /// <exception cref="ReplayFormatException">剩余字节不足。</exception>
    internal uint ReadUInt32()
    {
        Ensure(4);
        uint value = BinaryPrimitives.ReadUInt32LittleEndian(_buffer.Span.Slice(Position, 4));
        Position += 4;
        return value;
    }

    /// <summary>读 i32 小端。</summary>
    /// <returns>取值。</returns>
    /// <exception cref="ReplayFormatException">剩余字节不足。</exception>
    internal int ReadInt32()
    {
        Ensure(4);
        int value = BinaryPrimitives.ReadInt32LittleEndian(_buffer.Span.Slice(Position, 4));
        Position += 4;
        return value;
    }

    /// <summary>读 u64 小端。</summary>
    /// <returns>取值。</returns>
    /// <exception cref="ReplayFormatException">剩余字节不足。</exception>
    internal ulong ReadUInt64()
    {
        Ensure(8);
        ulong value = BinaryPrimitives.ReadUInt64LittleEndian(_buffer.Span.Slice(Position, 8));
        Position += 8;
        return value;
    }

    /// <summary>读 i64 小端。</summary>
    /// <returns>取值。</returns>
    /// <exception cref="ReplayFormatException">剩余字节不足。</exception>
    internal long ReadInt64()
    {
        Ensure(8);
        long value = BinaryPrimitives.ReadInt64LittleEndian(_buffer.Span.Slice(Position, 8));
        Position += 8;
        return value;
    }

    /// <summary>读一段字节并前进游标。</summary>
    /// <param name="count">字节数，非负。</param>
    /// <returns>被读段的只读视图；有效期至底层内存失效。</returns>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="count"/> 为负。</exception>
    /// <exception cref="ReplayFormatException">剩余字节不足。</exception>
    internal ReadOnlySpan<byte> ReadSpan(int count) => Take(count).Span;

    /// <summary>读一段字节并前进游标。</summary>
    /// <param name="count">字节数，非负。</param>
    /// <returns>被读段的只读内存。</returns>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="count"/> 为负。</exception>
    /// <exception cref="ReplayFormatException">剩余字节不足。</exception>
    internal ReadOnlyMemory<byte> ReadMemory(int count) => Take(count);

    /// <summary>读一段字节的副本。</summary>
    /// <param name="count">字节数，非负。</param>
    /// <returns>新数组。</returns>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="count"/> 为负。</exception>
    /// <exception cref="ReplayFormatException">剩余字节不足。</exception>
    internal byte[] ReadBytes(int count) => Take(count).ToArray();

    /// <summary>读 UTF-8 字符串：u16 字节长度前缀 + 字节。</summary>
    /// <returns>解码后的字符串；非法 UTF-8 字节按替换字符解码。</returns>
    /// <exception cref="ReplayFormatException">剩余字节不足。</exception>
    internal string ReadString()
    {
        int byteCount = ReadUInt16();
        return Encoding.UTF8.GetString(Take(byteCount).Span);
    }

    /// <summary>跳过一段字节。</summary>
    /// <param name="count">字节数，非负。</param>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="count"/> 为负。</exception>
    /// <exception cref="ReplayFormatException">剩余字节不足。</exception>
    internal void Skip(int count)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(count);
        Ensure(count);
        Position += count;
    }

    private ReadOnlyMemory<byte> Take(int count)
    {
        if (count < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(count), count, "读取字节数不能为负。");
        }

        Ensure(count);
        ReadOnlyMemory<byte> slice = _buffer.Slice(Position, count);
        Position += count;
        return slice;
    }

    private void Ensure(int count)
    {
        if (count > Remaining)
        {
            throw ReplayFormatException.At(
                ReplayErrorKind.Truncated,
                Position,
                expected: count + " 字节",
                actual: Remaining + " 字节");
        }
    }
}
