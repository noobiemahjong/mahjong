namespace Mahjong.Session.Replay;

/// <summary>
/// 回放写入的字节出口：文件实现与测试注入缝共用。写入不缓存跨帧状态，是否缓冲由实现决定。
/// </summary>
public interface IFileSink : IDisposable
{
    /// <summary>追加字节。</summary>
    /// <param name="data">要写出的字节；实现可在返回前复制，也可直接落盘。</param>
    void Write(ReadOnlySpan<byte> data);

    /// <summary>把已写字节刷到存储；没有新字节时也应可调用。</summary>
    void Flush();
}
