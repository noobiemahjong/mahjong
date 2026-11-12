using System.Net;

namespace Mahjong.Session.Network.Discovery;

/// <summary>一帧收到的 UDP 数据报：来源端点与原始字节。</summary>
/// <param name="From">发送方端点，来自套接字接收结果，不是报文内容。</param>
/// <param name="Payload">数据报原始字节；读取方不得改写，需要留存时先复制。</param>
public readonly record struct DiscoveryDatagram(IPEndPoint From, ReadOnlyMemory<byte> Payload);
