using System.Text.RegularExpressions;
using XNGPad.Core.Models;

namespace XNGPad.Core.Services;

/// <summary>
/// Single source of truth for proxy URL normalization and environment variables.
/// Local components must always bypass the proxy, otherwise XNGPad would cut
/// itself off from SearXNG/OpenCode/OwnApi on 127.0.0.1.
/// </summary>
public static class ProxyConfig
{
    public static readonly IReadOnlyList<string> ManagedKeys =
    [
        "HTTP_PROXY", "HTTPS_PROXY", "ALL_PROXY", "NO_PROXY",
        "http_proxy", "https_proxy", "all_proxy", "no_proxy",
        "NODE_USE_ENV_PROXY"
    ];

    private static readonly HashSet<string> AllowedSchemes = new(StringComparer.OrdinalIgnoreCase)
    {
        "http", "https", "socks4", "socks5", "socks5h"
    };

    public static bool TryNormalize(string? raw, out string normalized)
    {
        normalized = "";
        var text = (raw ?? "").Trim();
        if (text.Length == 0)
            return false;
        if (!text.Contains("://", StringComparison.Ordinal))
            text = "http://" + text;
        if (!Uri.TryCreate(text, UriKind.Absolute, out var uri))
            return false;
        if (!AllowedSchemes.Contains(uri.Scheme))
            return false;
        if (string.IsNullOrWhiteSpace(uri.Host))
            return false;
        var builder = new UriBuilder(uri);
        normalized = builder.Uri.GetLeftPart(UriPartial.Authority).TrimEnd('/');
        return true;
    }

    public static string EffectiveUrl(AppSettings settings)
    {
        if (settings.EgressEnabled)
            return $"http://127.0.0.1:{settings.ResolvedEgressPort()}";
        if (!settings.ProxyEnabled)
            return "";
        if (!TryNormalize(settings.ProxyUrl, out var baseUrl))
            return "";
        if (string.IsNullOrWhiteSpace(settings.ProxyUsername))
            return baseUrl;
        var builder = new UriBuilder(baseUrl + "/");
        var user = Uri.EscapeDataString(settings.ProxyUsername.Trim());
        var pass = Uri.EscapeDataString(settings.ProxyPassword ?? "");
        builder.UserName = user;
        builder.Password = pass;
        return builder.Uri.GetLeftPart(UriPartial.Authority).TrimEnd('/');
    }

    public static bool IsActive(AppSettings settings) => EffectiveUrl(settings).Length > 0;

    public static IReadOnlyList<string> BypassList(AppSettings settings)
    {
        var items = new List<string> { "localhost", "127.0.0.1", "::1" };
        foreach (var part in Regex.Split(settings.ProxyBypass ?? "", @"[,;\s]+"))
        {
            var value = part.Trim();
            if (value.Length == 0)
                continue;
            if (!items.Contains(value, StringComparer.OrdinalIgnoreCase))
                items.Add(value);
        }

        return items;
    }

    public static Dictionary<string, string> EnvironmentVariables(AppSettings settings)
    {
        var result = new Dictionary<string, string>(StringComparer.Ordinal);
        var url = EffectiveUrl(settings);
        if (url.Length == 0)
            return result;
        var noProxy = string.Join(",", BypassList(settings));
        result["HTTP_PROXY"] = url;
        result["HTTPS_PROXY"] = url;
        result["ALL_PROXY"] = url;
        result["NO_PROXY"] = noProxy;
        result["http_proxy"] = url;
        result["https_proxy"] = url;
        result["all_proxy"] = url;
        result["no_proxy"] = noProxy;
        // Node.js 24 fetch() honours the standard proxy variables only when this is on.
        result["NODE_USE_ENV_PROXY"] = "1";
        return result;
    }

    public static void ApplyToStartInfo(System.Diagnostics.ProcessStartInfo psi, AppSettings settings)
    {
        var env = EnvironmentVariables(settings);
        if (env.Count == 0)
            return;
        foreach (var key in ManagedKeys)
            psi.Environment.Remove(key);
        foreach (var pair in env)
            psi.Environment[pair.Key] = pair.Value;
    }

    /// <summary>
    /// Writes proxy variables into a local MCP node environment and removes them
    /// when the proxy is disabled. Remote nodes are always wrapped in schema-proxy,
    /// so they inherit the same variables.
    /// </summary>
    public static bool ApplyToNode(System.Text.Json.Nodes.JsonObject? node, AppSettings settings)
    {
        if (node == null)
            return false;
        if (node["command"] is not System.Text.Json.Nodes.JsonArray)
            return false;
        var env = EnvironmentVariables(settings);
        var bag = node["environment"] as System.Text.Json.Nodes.JsonObject;
        var changed = false;
        foreach (var key in ManagedKeys)
        {
            if (env.TryGetValue(key, out var value))
            {
                if (bag == null)
                {
                    bag = new System.Text.Json.Nodes.JsonObject();
                    node["environment"] = bag;
                }

                if (bag[key] is not System.Text.Json.Nodes.JsonValue existing
                    || !existing.TryGetValue<string>(out var text)
                    || text != value)
                {
                    bag[key] = value;
                    changed = true;
                }
            }
            else if (bag != null && bag.ContainsKey(key))
            {
                bag.Remove(key);
                changed = true;
            }
        }

        if (changed && bag != null && bag.Count == 0)
            node.Remove("environment");
        return changed;
    }

    public static bool IsProxyKey(string key) =>
        ManagedKeys.Contains(key, StringComparer.OrdinalIgnoreCase);
}
