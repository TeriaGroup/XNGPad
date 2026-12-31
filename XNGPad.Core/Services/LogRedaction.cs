using System.Text.RegularExpressions;

namespace XNGPad.Core.Services;

/// <summary>
/// Masks tokens, API keys, cookies and URL credentials before a line reaches a
/// log file. Logs are shared in bug reports, so nothing secret may leak there.
/// </summary>
public static partial class LogRedaction
{
    [GeneratedRegex(@"(?i)\b(bearer|basic)\s+[A-Za-z0-9._~+/=-]{8,}")]
    private static partial Regex AuthHeader();

    [GeneratedRegex(@"(?i)\b(sk|pk|rk|ak|ghp|gho|github_pat|xoxb|xoxp|AIza)[-_A-Za-z0-9]{10,}")]
    private static partial Regex KeyToken();

    [GeneratedRegex(@"(?i)\b(token|key|api[_-]?key|secret|password|passwd|pwd|authorization|cookie|session)(\s*[=:]\s*)([^\s&""'<>]+)")]
    private static partial Regex NamedValue();

    [GeneratedRegex(@"(?i)([a-z][a-z0-9+.-]*://[^:/\s@]+):([^@/\s]+)@")]
    private static partial Regex UrlCredentials();

    public static string Redact(string? text)
    {
        if (string.IsNullOrEmpty(text))
            return text ?? "";
        var result = AuthHeader().Replace(text, m => m.Groups[1].Value + " ***");
        result = KeyToken().Replace(result, m => m.Value[..Math.Min(4, m.Value.Length)] + "***");
        result = NamedValue().Replace(result, m => m.Groups[1].Value + m.Groups[2].Value + "***");
        result = UrlCredentials().Replace(result, m => m.Groups[1].Value + ":***@");
        return result;
    }
}
