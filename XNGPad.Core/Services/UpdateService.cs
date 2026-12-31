using System.Diagnostics;
using System.Net.Http;
using System.Reflection;
using System.Security.Cryptography;
using System.Text.Json;

namespace XNGPad.Core.Services;

public sealed record UpdateInfo(
    string Version,
    string Tag,
    string AssetName,
    string DownloadUrl,
    string Sha256);

/// <summary>
/// Portable self-update: checks the latest GitHub release, downloads
/// XNGPad.exe next to the running portable executable, verifies its SHA-256
/// and swaps it on the next start. If the new build does not report a
/// successful start, the previous exe is restored automatically.
/// </summary>
public static class UpdateService
{
    public const string Repo = "TeriaGroup/XNGPad";
    public const string LatestReleaseUrl = "https://api.github.com/repos/" + Repo + "/releases/latest";
    public const string UpdateFileName = "XNGPad.update.exe";
    public const string StartedMarkerName = "XNGPad.update.ok";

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

    public static string StartedMarkerPath(string exePath)
    {
        var dir = Path.GetDirectoryName(exePath);
        return string.IsNullOrEmpty(dir) ? StartedMarkerName : Path.Combine(dir, StartedMarkerName);
    }

    /// <summary>Called by a freshly updated build once its window is up.</summary>
    public static void MarkStarted()
    {
        try
        {
            var exe = Environment.ProcessPath;
            if (!string.IsNullOrEmpty(exe))
                File.WriteAllText(StartedMarkerPath(exe), "ok");
        }
        catch
        {
            // marker is best effort
        }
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

    private static string NormalizeSha256(string? value)
    {
        var text = (value ?? "").Trim();
        if (text.StartsWith("sha256:", StringComparison.OrdinalIgnoreCase))
            text = text["sha256:".Length..];
        if (text.Length != 64)
            return "";
        foreach (var c in text)
        {
            if (!Uri.IsHexDigit(c))
                return "";
        }
        return text.ToLowerInvariant();
    }

    /// <summary>Returns an update only when the release has an exe asset with a SHA-256 and is newer.</summary>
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
                var match = System.Text.RegularExpressions.Regex.Match(name, @"\d+(?:\.\d+)+");
                version = match.Success ? match.Value : "";
            }
            if (version.Length == 0 || CompareVersions(version, currentVersion) <= 0)
                return null;
            if (!root.TryGetProperty("assets", out var assets) || assets.ValueKind != JsonValueKind.Array)
                return null;
            string? assetName = null;
            string? url = null;
            string? sha = null;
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
                    sha = asset.TryGetProperty("digest", out var dg) ? NormalizeSha256(dg.GetString()) : "";
                    break;
                }
                if (assetText.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) && assetName == null)
                {
                    assetName = assetText;
                    url = assetUrl;
                    sha = asset.TryGetProperty("digest", out var dg2) ? NormalizeSha256(dg2.GetString()) : "";
                }
            }
            // Never install an update without a verifiable checksum.
            if (assetName == null || url == null || string.IsNullOrEmpty(sha))
                return null;
            return new UpdateInfo(version, tag, assetName, url, sha);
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

    public static async Task<bool> DownloadAsync(
        HttpClient http,
        UpdateInfo info,
        string targetPath,
        IProgress<double>? progress = null,
        CancellationToken ct = default)
    {
        var part = targetPath + ".part";
        try
        {
            var expected = NormalizeSha256(info.Sha256);
            if (expected.Length == 0)
                return false;
            Directory.CreateDirectory(Path.GetDirectoryName(targetPath)!);
            using var request = new HttpRequestMessage(HttpMethod.Get, info.DownloadUrl);
            request.Headers.UserAgent.ParseAdd("XNGPad/" + CurrentVersion);
            using var response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode)
                return false;
            var total = response.Content.Headers.ContentLength ?? -1;
            using var sha = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            await using (var source = await response.Content.ReadAsStreamAsync(ct).ConfigureAwait(false))
            await using (var destination = File.Create(part))
            {
                var buffer = new byte[81920];
                long received = 0;
                int read;
                while ((read = await source.ReadAsync(buffer, ct).ConfigureAwait(false)) > 0)
                {
                    sha.AppendData(buffer, 0, read);
                    await destination.WriteAsync(buffer.AsMemory(0, read), ct).ConfigureAwait(false);
                    received += read;
                    if (total > 0)
                        progress?.Report((double)received / total);
                }
            }
            var actual = Convert.ToHexString(sha.GetHashAndReset()).ToLowerInvariant();
            if (!string.Equals(actual, expected, StringComparison.OrdinalIgnoreCase))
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
            File.Move(part, targetPath, overwrite: true);
            progress?.Report(1.0);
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
    /// Swaps a downloaded update in place of the running portable exe, starts
    /// the new version and waits for its "started" marker. If the new build
    /// exits or never reports a successful start, the old exe is restored.
    /// Returns true only when the new version is running.
    /// </summary>
    public static bool TryApplyPending(
        string exePath,
        Func<string, Process?>? start = null,
        TimeSpan? startupTimeout = null)
    {
        var update = UpdateFilePath(exePath);
        if (!File.Exists(update) || !File.Exists(exePath))
            return false;
        var old = exePath + ".old";
        var marker = StartedMarkerPath(exePath);
        try
        {
            try
            {
                if (File.Exists(marker))
                    File.Delete(marker);
            }
            catch
            {
                // ignored
            }
            if (File.Exists(old))
                File.Delete(old);
            File.Move(exePath, old);
            try
            {
                File.Move(update, exePath);
            }
            catch
            {
                if (!File.Exists(exePath) && File.Exists(old))
                    File.Move(old, exePath);
                return false;
            }
        }
        catch
        {
            return false;
        }

        Process? launched;
        try
        {
            var launcher = start ?? (path => Process.Start(new ProcessStartInfo
            {
                FileName = path,
                WorkingDirectory = Path.GetDirectoryName(path) ?? "",
                UseShellExecute = false
            }));
            launched = launcher(exePath);
        }
        catch
        {
            RestoreOld(exePath, old);
            return false;
        }

        // Null means the caller only staged the swap (tests / manual start).
        if (launched == null)
            return true;

        var timeout = startupTimeout ?? TimeSpan.FromSeconds(15);
        var deadline = DateTime.UtcNow + timeout;
        var started = false;
        try
        {
            while (DateTime.UtcNow < deadline)
            {
                if (File.Exists(marker))
                {
                    started = true;
                    break;
                }
                if (launched.HasExited)
                {
                    started = File.Exists(marker) && launched.ExitCode == 0;
                    break;
                }
                Thread.Sleep(150);
            }
        }
        catch
        {
            started = false;
        }

        try
        {
            if (File.Exists(marker))
                File.Delete(marker);
        }
        catch
        {
            // ignored
        }

        if (started)
            return true;

        try
        {
            if (!launched.HasExited)
                launched.Kill(entireProcessTree: true);
        }
        catch
        {
            // ignored
        }
        RestoreOld(exePath, old);
        return false;
    }

    private static void RestoreOld(string exePath, string old)
    {
        try
        {
            if (File.Exists(old))
            {
                var failed = exePath + ".failed";
                try
                {
                    if (File.Exists(failed))
                        File.Delete(failed);
                }
                catch
                {
                    // ignored
                }
                try
                {
                    File.Move(exePath, failed, overwrite: true);
                }
                catch
                {
                    // ignored
                }
                File.Move(old, exePath, overwrite: true);
            }
        }
        catch
        {
            // ignored
        }
    }
}
