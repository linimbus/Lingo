using System.Net;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Data.Sqlite;

namespace LingoAgent;

/// <summary>
/// Parses, validates and shares the http/https/socks5 proxy used for software updates.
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

        string userInfo = string.IsNullOrEmpty(uri.UserInfo) ? string.Empty : uri.UserInfo + "@";
        proxy = scheme + "://" + userInfo + uri.Authority;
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

        var webProxy = new WebProxy(new Uri(uri.Scheme + "://" + uri.Authority))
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
    /// Mirrors the proxy into the local MCP configuration when present, so software updates
    /// performed by lingo-mcp use the proxy configured here.
    /// </summary>
    public static void SyncToMcpConfig(string proxy)
    {
        try
        {
            string appData = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
            string controlDir = Path.Combine(appData, "LingoControl");
            string dbPath = Path.Combine(controlDir, "lingo.db");
            string jsonPath = Path.Combine(controlDir, "mcp.json");

            if (File.Exists(dbPath))
            {
                using SqliteConnection connection = new($"Data Source={dbPath};Pooling=False");
                connection.Open();
                using SqliteCommand command = connection.CreateCommand();
                command.CommandText = "SELECT json FROM mcp_config WHERE id = 1 LIMIT 1";
                object? value = command.ExecuteScalar();
                string json = value as string ?? "{}";
                JsonNode? node = JsonNode.Parse(json);
                if (node is JsonObject obj)
                {
                    obj["proxy"] = proxy;
                    using SqliteCommand update = connection.CreateCommand();
                    update.CommandText = "UPDATE mcp_config SET json = @json WHERE id = 1";
                    update.Parameters.AddWithValue("@json", obj.ToJsonString(AgentJson.Options));
                    update.ExecuteNonQuery();
                }

                return;
            }

            if (File.Exists(jsonPath))
            {
                JsonNode? node = JsonNode.Parse(File.ReadAllText(jsonPath));
                if (node is JsonObject obj)
                {
                    obj["proxy"] = proxy;
                    File.WriteAllText(jsonPath, obj.ToJsonString(AgentJson.Options));
                }
            }
        }
        catch
        {
            // MCP may not be installed; update falls back to reading the Agent config directly.
        }
    }
}
