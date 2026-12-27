using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;

namespace LingoMcp;

public sealed record BindAddressOption(string Address, string Description)
{
    public string Display => $"{Address} — {Description}";

    public override string ToString() => Display;
}

/// <summary>Enumerates bindable loopback, wildcard and current system IPv4/IPv6 addresses.</summary>
public static class McpNetwork
{
    public static IReadOnlyList<BindAddressOption> GetBindOptions()
    {
        var options = new List<BindAddressOption>
        {
            new("127.0.0.1", "本地 IPv4"),
            new("::1", "本地 IPv6"),
            new("0.0.0.0", "所有 IPv4 网卡"),
            new("::", "所有 IPv6 网卡"),
        };

        var seen = new HashSet<string>(options.Select(o => o.Address), StringComparer.OrdinalIgnoreCase);
        try
        {
            foreach (NetworkInterface nic in NetworkInterface.GetAllNetworkInterfaces())
            {
                if (nic.OperationalStatus != OperationalStatus.Up)
                {
                    continue;
                }

                foreach (UnicastIPAddressInformation unicast in nic.GetIPProperties().UnicastAddresses)
                {
                    IPAddress address = unicast.Address;
                    if (address.AddressFamily is not (AddressFamily.InterNetwork or AddressFamily.InterNetworkV6))
                    {
                        continue;
                    }

                    if (IPAddress.IsLoopback(address) ||
                        (address.AddressFamily == AddressFamily.InterNetworkV6 && address.IsIPv6LinkLocal))
                    {
                        continue;
                    }

                    string text = address.ToString();
                    if (!seen.Add(text))
                    {
                        continue;
                    }

                    string family = address.AddressFamily == AddressFamily.InterNetwork ? "系统 IPv4" : "系统 IPv6";
                    string name = string.IsNullOrWhiteSpace(nic.Name) ? nic.Description : nic.Name;
                    options.Add(new BindAddressOption(text, $"{family} · {name}"));
                }
            }
        }
        catch
        {
            // Enumeration is best-effort; loopback/wildcard options remain available.
        }

        return options;
    }

    public static IPAddress ResolveBindAddress(string value)
    {
        string text = (value ?? string.Empty).Trim();
        if (text.Length == 0 || string.Equals(text, "localhost", StringComparison.OrdinalIgnoreCase))
        {
            return IPAddress.Loopback;
        }

        if (text is "*" or "any")
        {
            return IPAddress.Any;
        }

        return IPAddress.Parse(text);
    }

    public static string FormatHostForUrl(string address)
    {
        string text = (address ?? string.Empty).Trim();
        if (text.Contains(':', StringComparison.Ordinal) && !text.StartsWith('['))
        {
            return "[" + text + "]";
        }

        return text;
    }

    public static bool IsWildcard(string address)
    {
        return address is "0.0.0.0" or "::" or "*";
    }

    public static string BuildEndpoint(string address, int port)
    {
        return $"http://{FormatHostForUrl(address)}:{port}/mcp";
    }
}
