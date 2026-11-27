using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;

namespace MauiApp1.Services;

public sealed record LocalAddress(string IP, string Interface, string Kind)
{
    public override string ToString() => $"{IP} ({Interface})";
}

/// <summary>
/// 本机地址 / 广播地址工具。手机和电脑要在同一个网段，电脑靠广播找手机，
/// 手机也要靠广播“喂”给电脑，所以两边都得算对定向广播地址。
/// </summary>
public static class NetUtil
{
    private static readonly object Sync = new();
    private static IReadOnlyList<LocalAddress> _cached = Array.Empty<LocalAddress>();
    private static DateTime _cachedAt = DateTime.MinValue;

    public static IReadOnlyList<LocalAddress> LocalAddresses(bool refresh = false)
    {
        lock (Sync)
        {
            if (!refresh && DateTime.UtcNow - _cachedAt < TimeSpan.FromSeconds(3) && _cached.Count > 0)
            {
                return _cached;
            }

            _cached = Enumerate();
            _cachedAt = DateTime.UtcNow;
            return _cached;
        }
    }

    public static string? PrimaryIPv4() => LocalAddresses().FirstOrDefault()?.IP;

    /// <summary>本机 unicast 地址（不含回环），用来忽略自己广播回来的包。</summary>
    public static bool IsLocal(IPAddress address)
    {
        var text = address.ToString();
        return LocalAddresses().Any(a => string.Equals(a.IP, text, StringComparison.Ordinal));
    }

    /// <summary>所有能发到的广播目标：各网段的定向广播 + 255.255.255.255。</summary>
    public static IReadOnlyList<IPEndPoint> BroadcastTargets(int port)
    {
        var result = new List<IPEndPoint>();
        var seen = new HashSet<string>(StringComparer.Ordinal);

        void Add(byte[] bytes)
        {
            var ip = new IPAddress(bytes);
            if (seen.Add(ip.ToString()))
            {
                result.Add(new IPEndPoint(ip, port));
            }
        }

        foreach (var ni in SafeInterfaces())
        {
            if (ni.OperationalStatus != OperationalStatus.Up)
            {
                continue;
            }

            if (ni.NetworkInterfaceType is NetworkInterfaceType.Loopback or NetworkInterfaceType.Tunnel)
            {
                continue;
            }

            IPInterfaceProperties props;
            try
            {
                props = ni.GetIPProperties();
            }
            catch
            {
                continue;
            }

            foreach (var unicast in props.UnicastAddresses)
            {
                if (unicast.Address.AddressFamily != AddressFamily.InterNetwork)
                {
                    continue;
                }

                var bytes = unicast.Address.GetAddressBytes();
                if (bytes[0] == 127 || (bytes[0] == 169 && bytes[1] == 254))
                {
                    continue;
                }

                var prefix = unicast.PrefixLength;
                if (prefix is < 1 or > 30)
                {
                    prefix = 24;
                }

                var ip = ((uint)bytes[0] << 24) | ((uint)bytes[1] << 16) | ((uint)bytes[2] << 8) | bytes[3];
                var mask = 0xFFFFFFFFu << (32 - prefix);
                var broadcast = ip | ~mask;
                Add(new[]
                {
                    (byte)(broadcast >> 24),
                    (byte)(broadcast >> 16),
                    (byte)(broadcast >> 8),
                    (byte)broadcast,
                });
            }
        }

        Add(new byte[] { 255, 255, 255, 255 });
        return result;
    }

    private static IReadOnlyList<LocalAddress> Enumerate()
    {
        var list = new List<(int Order, LocalAddress Value)>();

        foreach (var ni in SafeInterfaces())
        {
            if (ni.OperationalStatus != OperationalStatus.Up)
            {
                continue;
            }

            if (ni.NetworkInterfaceType == NetworkInterfaceType.Loopback)
            {
                continue;
            }

            IPInterfaceProperties props;
            try
            {
                props = ni.GetIPProperties();
            }
            catch
            {
                continue;
            }

            foreach (var unicast in props.UnicastAddresses)
            {
                if (unicast.Address.AddressFamily != AddressFamily.InterNetwork)
                {
                    continue;
                }

                var text = unicast.Address.ToString();
                if (text.StartsWith("127.", StringComparison.Ordinal) ||
                    text.StartsWith("169.254.", StringComparison.Ordinal))
                {
                    continue;
                }

                var isWifi = ni.NetworkInterfaceType == NetworkInterfaceType.Wireless80211 ||
                             ni.Name.StartsWith("wlan", StringComparison.OrdinalIgnoreCase) ||
                             ni.Name.StartsWith("swlan", StringComparison.OrdinalIgnoreCase) ||
                             ni.Name.StartsWith("ap", StringComparison.OrdinalIgnoreCase);

                var kind = isWifi ? "WiFi" : ni.NetworkInterfaceType == NetworkInterfaceType.Ethernet ? "以太网" : "其它";

                list.Add((isWifi ? 0 : 1, new LocalAddress(text, ni.Name, kind)));
            }
        }

        return list
            .OrderBy(x => x.Order)
            .ThenBy(x => x.Value.Interface, StringComparer.Ordinal)
            .Select(x => x.Value)
            .ToList();
    }

    private static IEnumerable<NetworkInterface> SafeInterfaces()
    {
        try
        {
            return NetworkInterface.GetAllNetworkInterfaces();
        }
        catch
        {
            return Array.Empty<NetworkInterface>();
        }
    }
}
