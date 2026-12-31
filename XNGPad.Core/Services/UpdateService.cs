using System.Diagnostics;
using System.Net.Http;
using System.Reflection;
using System.Text.Json;

namespace XNGPad.Core.Services;

public sealed record UpdateInfo(string Version, string Tag, string AssetName, string DownloadUrl);

/// <summary>
/// Portable self-update: checks the latest GitHub release, downloads
/// XNGPad.exe next to the running portable executable and swaps it on the
/// next start. Renaming a running exe is allowed on Windows, so the swap is
/// done before the UI starts and the fresh build is launched afterwards.
/// </summary>
public static class UpdateService
{
    public const string Repo = "TeriaGroup/XNGPad";
    public const string LatestReleaseUrl = "https://api.github.com/repos/" + Repo + "/releases/latest";
    public const string UpdateFileName = "XNGPad.update.exe";

    public static string CurrentVersion
    {
        get
        {
            var version = Assembly.GetEntryAssembly()?.GetName().Version;
            if (version == null)
                return "0.0.0";
            return $"{version.Major}.{version.Minor}.{version.Build}";
        }
    }

    public static string UpdateFilePath(string exePath)
    {
        var dir = Path.GetDirectoryName(exePath);
        return string.IsNullOrEmpty(dir) ? UpdateFileName : Path.Combine(dir, UpdateFileName);
    }

    /// <summary>Compares dotted versions; a leading "v" is ignored.</summary>
    public static int CompareVersions(string left, string right)
    {
        var a = ParseVersion(left);
        var b = ParseVersion(right);
        var length = Math.Max(a.Length, b.Length);
        for (var i = 0; i < length; i++)
        {
            var x = i < a.Length ? a[i] : 0;
            var y = i < b.Length ? b[i] : 0;
            if (x != y)
                return x < y ? -1 : 1;
        }
        return 0;
    }

    private static int[] ParseVersion(string? value)
    {
        var text = (value ?? "").Trim().TrimStart('v', 'V');
        var dash = text.IndexOfAny(['-', '+']);
        if (dash >= 0)
            text = text[..dash];
        var parts = text.Split('.', StringSplitOptions.RemoveEmptyEntries);
        var numbers = new int[parts.Length];
        for (var i = 0; i < parts.Length; i++)
            int.TryParse(parts[i], out numbers[i]);
        return numbers;
    }

    /// <summary>Returns an update only when the release has an exe asset and is newer.</summary>
    public static UpdateInfo? SelectUpdate(string currentVersion, string releaseJson)
    {
        try
        {
            using var doc = JsonDocument.Parse(releaseJson);
            var root = doc.RootElement;
            var tag = root.TryGetProperty("tag_name", out var tagEl) ? tagEl.GetString() ?? "" : "";
            var name = root.TryGetProperty("name", out var nameEl) ? nameEl.GetString() ?? "" : "";
            var version = tag.TrimStart('v', 'V');
            if (version.Length == 0)
            {
                // Fall back to the first number in the release name.
                var match = System.Text.RegularExpressions.Regex.Match(name, @"\d+(?:\.\d+)+");
                version = match.Success ? match.Value : "";
            }
            if (version.Length == 0 || CompareVersions(version, currentVersion) <= 0)
                return null;
            if (!root.TryGetProperty("assets", out var assets) || assets.ValueKind != JsonValueKind.Array)
                return null;
            string? assetName = null;
            string? url = null;
            foreach (var asset in assets.EnumerateArray())
            {
                var assetText = asset.TryGetProperty("name", out var an) ? an.GetString() ?? "" : "";
                var assetUrl = asset.TryGetProperty("browser_download_url", out var au) ? au.GetString() ?? "" : "";
                if (string.IsNullOrEmpty(assetText) || string.IsNullOrEmpty(assetUrl))
                    continue;
                if (assetText.Equals("XNGPad.exe", StringComparison.OrdinalIgnoreCase))
                {
                    assetName = assetText;
                    url = assetUrl;
                    break;
                }
                if (assetText.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) && assetName == null)
                {
                    assetName = assetText;
                    url = assetUrl;
                }
            }
            if (assetName == null || url == null)
                return null;
            return new UpdateInfo(version, tag, assetName, url);
        }
        catch
        {
            return null;
        }
    }

    public static async Task<UpdateInfo?> CheckAsync(HttpClient http, string currentVersion, CancellationToken ct = default)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, LatestReleaseUrl);
        request.Headers.UserAgent.ParseAdd("XNGPad/" + currentVersion);
        request.Headers.Accept.ParseAdd("application/vnd.github+json");
        using var response = await http.SendAsync(request, ct).ConfigureAwait(false);
        if (!response.IsSuccessStatusCode)
            return null;
        var json = await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
        return SelectUpdate(currentVersion, json);
    }

    public static async Task<bool> DownloadAsync(HttpClient http, UpdateInfo info, string targetPath, CancellationToken ct = default)
    {
        var part = targetPath + ".part";
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(targetPath)!);
            using var request = new HttpRequestMessage(HttpMethod.Get, info.DownloadUrl);
            request.Headers.UserAgent.ParseAdd("XNGPad/" + CurrentVersion);
            using var response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode)
                return false;
            await using (var source = await response.Content.ReadAsStreamAsync(ct).ConfigureAwait(false))
            await using (var destination = File.Create(part))
            {
                await source.CopyToAsync(destination, ct).ConfigureAwait(false);
            }
            if (new FileInfo(part).Length < 1024 * 1024)
                return false;
            File.Move(part, targetPath, overwrite: true);
            return true;
        }
        catch
        {
            try
            {
                if (File.Exists(part))
                    File.Delete(part);
            }
            catch
            {
                // ignored
            }
            return false;
        }
    }

    /// <summary>
    /// Swaps a downloaded update in place of the running portable exe and
    /// starts the new version. Returns false when there is nothing to apply.
    /// </summary>
    public static bool TryApplyPending(string exePath, Func<string, Process?>? start = null)
    {
        var update = UpdateFilePath(exePath);
        if (!File.Exists(update) || !File.Exists(exePath))
            return false;
        var old = exePath + ".old";
        try
        {
            if (File.Exists(old))
                File.Delete(old);
            File.Move(exePath, old);
            try
            {
                File.Move(update, exePath);
            }
            catch
            {
                // Put the original exe back if the update cannot be moved in.
                if (!File.Exists(exePath) && File.Exists(old))
                    File.Move(old, exePath);
                return false;
            }
        }
        catch
        {
            return false;
        }

        try
        {
            var launcher = start ?? (path => Process.Start(new ProcessStartInfo
            {
                FileName = path,
                WorkingDirectory = Path.GetDirectoryName(path) ?? "",
                UseShellExecute = false
            }));
            launcher(exePath);
        }
        catch
        {
            // The update is already in place; the user can start it manually.
        }
        return true;
    }
}
