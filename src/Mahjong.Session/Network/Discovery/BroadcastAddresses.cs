using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;

namespace Mahjong.Session.Network.Discovery;

/// <summary>
/// 推导一轮发现的目标地址：每个启用网段的定向广播、255.255.255.255，以及按需的回环地址。
/// 网卡枚举失败时仍返回全局广播（与回环）；地址去重且保持稳定顺序。
/// </summary>
internal static class BroadcastAddresses
{
    /// <summary>按 <c>(ip &amp; mask) | ~mask</c> 逐字节推导 IPv4 定向广播。</summary>
    /// <param name="address">IPv4 单播地址。</param>
    /// <param name="mask">IPv4 子网掩码。</param>
    /// <returns>定向广播地址；任一参数不是 4 字节 IPv4 时返回 <c>null</c>。</returns>
    internal static IPAddress? ComputeDirectedBroadcast(IPAddress address, IPAddress mask)
    {
        ArgumentNullException.ThrowIfNull(address);
        ArgumentNullException.ThrowIfNull(mask);

        if (address.AddressFamily != AddressFamily.InterNetwork
            || mask.AddressFamily != AddressFamily.InterNetwork)
        {
            return null;
        }

        byte[] addressBytes = address.GetAddressBytes();
        byte[] maskBytes = mask.GetAddressBytes();
        if (addressBytes.Length != 4 || maskBytes.Length != 4)
        {
            return null;
        }

        byte[] broadcastBytes = new byte[4];
        for (int index = 0; index < broadcastBytes.Length; index++)
        {
            broadcastBytes[index] = (byte)((addressBytes[index] & maskBytes[index]) | (byte)~maskBytes[index]);
        }

        return new IPAddress(broadcastBytes);
    }

    /// <summary>枚举目标地址：定向广播在前，随后 255.255.255.255，最后按需回环；重复地址只留一次。</summary>
    /// <param name="probeLoopback">为 true 时并入 <see cref="IPAddress.Loopback"/>。</param>
    /// <returns>去重后的 IPv4 目标地址。</returns>
    internal static IReadOnlyList<IPAddress> ResolveTargets(bool probeLoopback)
    {
        List<IPAddress> targets = [];
        HashSet<IPAddress> seen = [];

        try
        {
            foreach (NetworkInterface networkInterface in NetworkInterface.GetAllNetworkInterfaces())
            {
                if (networkInterface.OperationalStatus != OperationalStatus.Up
                    || networkInterface.NetworkInterfaceType == NetworkInterfaceType.Loopback)
                {
                    continue;
                }

                IPInterfaceProperties properties;
                try
                {
                    properties = networkInterface.GetIPProperties();
                }
                catch (NetworkInformationException)
                {
                    continue;
                }

                foreach (UnicastIPAddressInformation unicast in properties.UnicastAddresses)
                {
                    if (unicast.Address.AddressFamily != AddressFamily.InterNetwork)
                    {
                        continue;
                    }

                    IPAddress? mask;
                    try
                    {
                        mask = unicast.IPv4Mask;
                    }
                    catch (NetworkInformationException)
                    {
                        continue;
                    }

                    if (mask is null)
                    {
                        continue;
                    }

                    IPAddress? directedBroadcast = ComputeDirectedBroadcast(unicast.Address, mask);
                    if (directedBroadcast is not null)
                    {
                        Add(targets, seen, directedBroadcast);
                    }
                }
            }
        }
        catch (NetworkInformationException)
        {
        }

        Add(targets, seen, IPAddress.Broadcast);

        if (probeLoopback)
        {
            Add(targets, seen, IPAddress.Loopback);
        }

        return targets;
    }

    private static void Add(List<IPAddress> targets, HashSet<IPAddress> seen, IPAddress address)
    {
        if (seen.Add(address))
        {
            targets.Add(address);
        }
    }
}
