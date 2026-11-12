namespace Mahjong.Session.Network.Discovery;

/// <summary>
/// 发现服务启动失败的原因分类；数值映射自绑定套接字时的错误，只在进程内使用，不落盘、不上网。
/// </summary>
public enum DiscoveryStartError : byte
{
    /// <summary>没有错误，服务已开始监听。</summary>
    None = 0,

    /// <summary>发现端口已被占用。</summary>
    PortInUse = 1,

    /// <summary>绑定地址在本机不可用或地址族不被支持。</summary>
    AddressUnavailable = 2,

    /// <summary>绑定被系统权限拒绝（例如端口落在受限区间）。</summary>
    AccessDenied = 3,
}
