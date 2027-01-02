using System.Net;
using System.Text.Json;
using Microsoft.Data.Sqlite;

namespace LingoMcp;

/// <summary>
/// Parses, validates and applies the http/https/socks5 proxy used for software updates.
/// An empty value means direct connection (no proxy).
/// </summary>
public static class ProxyConfig
{
    private static readonly HashSet<string> AllowedSchemes = new(StringComparer.OrdinalIgnoreCase)
    {
        "http", "https", "socks5", "socks5h",
    };

    public static bool TryNormalize(string? raw, out string proxy, out string error)
    {
        proxy = string.Empty;
        error = string.Empty;
        string value = (raw ?? string.Empty).Trim();
        if (value.Length == 0)
        {
            return true;
        }

        if (!value.Contains("://", StringComparison.Ordinal))
        {
            value = "http://" + value;
        }

        if (!Uri.TryCreate(value, UriKind.Absolute, out Uri? uri))
        {
            error = "代理地址格式无效，请填写 主机:端口 或 http/https/socks5://主机:端口。";
            return false;
        }

        string scheme = uri.Scheme.ToLowerInvariant();
        if (!AllowedSchemes.Contains(scheme))
        {
            error = "代理协议仅支持 http、https 或 socks5。";
            return false;
        }

        if (string.IsNullOrWhiteSpace(uri.Host) || uri.Port < 1 || uri.Port > 65535)
        {
            error = "代理地址必须包含有效的主机和端口（例如 127.0.0.1:7890）。";
            return false;
        }

        string authority = uri.Authority;
        string userInfo = string.IsNullOrEmpty(uri.UserInfo) ? string.Empty : uri.UserInfo + "@";
        proxy = scheme + "://" + userInfo + authority;
        return true;
    }

    public static string Normalize(string? raw)
    {
        if (!TryNormalize(raw, out string proxy, out string error))
        {
            throw new FormatException(error);
        }

        return proxy;
    }

    /// <summary>Combines the protocol combo value and the address text box into a normalized proxy string.</summary>
    public static bool TryCompose(string? scheme, string? address, out string proxy, out string error)
    {
        string trimmedAddress = (address ?? string.Empty).Trim();
        if (trimmedAddress.Length == 0)
        {
            proxy = string.Empty;
            error = string.Empty;
            return true;
        }

        string trimmedScheme = (scheme ?? string.Empty).Trim().ToLowerInvariant();
        string raw = trimmedAddress.Contains("://", StringComparison.Ordinal)
            ? trimmedAddress
            : (string.IsNullOrEmpty(trimmedScheme) ? "http://" : trimmedScheme + "://") + trimmedAddress;
        return TryNormalize(raw, out proxy, out error);
    }

    public static (string Scheme, string Address) Split(string? proxy)
    {
        if (!TryNormalize(proxy, out string normalized, out _) || normalized.Length == 0)
        {
            return (string.Empty, string.Empty);
        }

        Uri uri = new(normalized);
        string scheme = uri.Scheme.Equals("socks5h", StringComparison.OrdinalIgnoreCase) ? "socks5" : uri.Scheme;
        string userInfo = string.IsNullOrEmpty(uri.UserInfo) ? string.Empty : uri.UserInfo + "@";
        return (scheme, userInfo + uri.Authority);
    }

    public static WebProxy? CreateWebProxy(string? proxy)
    {
        if (!TryNormalize(proxy, out string normalized, out _) || normalized.Length == 0)
        {
            return null;
        }

        Uri uri = new(normalized);
        NetworkCredential? credential = null;
        if (!string.IsNullOrEmpty(uri.UserInfo))
        {
            string rawUser = Uri.UnescapeDataString(uri.UserInfo);
            int separator = rawUser.IndexOf(':');
            string user = separator >= 0 ? rawUser[..separator] : rawUser;
            string password = separator >= 0 ? rawUser[(separator + 1)..] : string.Empty;
            credential = new NetworkCredential(user, password);
        }

        var proxyUri = new Uri(uri.Scheme + "://" + uri.Authority);
        var webProxy = new WebProxy(proxyUri)
        {
            BypassProxyOnLocal = false,
        };
        if (credential is not null)
        {
            webProxy.Credentials = credential;
        }

        return webProxy;
    }

    /// <summary>
    /// Falls back to the proxy configured in LinGo Agent when MCP has no proxy of its own,
    /// so a proxy set in either settings window applies to software updates.
    /// </summary>
    public static string ReadAgentProxy()
    {
        try
        {
            string appData = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
            string dbPath = Path.Combine(appData, "LingoAgent", "agent.db");
            if (!File.Exists(dbPath))
            {
                return string.Empty;
            }

            using SqliteConnection connection = new($"Data Source={dbPath};Mode=ReadOnly;Pooling=False");
            connection.Open();
            using SqliteCommand command = connection.CreateCommand();
            command.CommandText = "SELECT config_json FROM app_config WHERE id = 1 LIMIT 1";
            object? value = command.ExecuteScalar();
            if (value is not string json || string.IsNullOrWhiteSpace(json))
            {
                return string.Empty;
            }

            using JsonDocument document = JsonDocument.Parse(json);
            if (document.RootElement.TryGetProperty("Proxy", out JsonElement proxyElement) ||
                document.RootElement.TryGetProperty("proxy", out proxyElement))
            {
                return TryNormalize(proxyElement.ValueKind == JsonValueKind.String ? proxyElement.GetString() : string.Empty,
                    out string proxy, out _) ? proxy : string.Empty;
            }
        }
        catch
        {
            // Agent configuration is optional.
        }

        return string.Empty;
    }
}
