using System.ComponentModel;
using System.Diagnostics;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using XNGPad.Core.Models;

namespace XNGPad.Core.Services;

public sealed record DeepSeekStatus(bool Deployed, bool Running, string Dir, int Port);

/// <summary>
/// Deploys and runs the local OwnApi/DeepSeek bridge without asking the user
/// to touch Python by hand. Source comes from an existing folder (settings or
/// the known local checkout) and is copied into a managed folder if needed.
/// </summary>
public sealed class DeepSeekBridgeService
{
    public const string ProviderId = OpenCodeService.DeepSeekProviderId;
    public const int DefaultPort = 8000;

    public const string DefaultUserAgent =
        "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/151.0.0.0 Safari/537.36";

    public static readonly TimeSpan SetupTimeout = TimeSpan.FromMinutes(20);
    public static readonly TimeSpan LoginTimeout = TimeSpan.FromMinutes(12);

    private static readonly JsonSerializerOptions JsonOptions = new() { PropertyNameCaseInsensitive = true };

    private readonly IProcessRunner _runner;
    private readonly InstallService _install;
    private readonly HttpClient _localHttp;

    public DeepSeekBridgeService(IProcessRunner runner, InstallService install)
    {
        _runner = runner;
        _install = install;
        var handler = new SocketsHttpHandler { UseProxy = false };
        _localHttp = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(4) };
    }

    public static string AppDataDir() => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
        Constants.SettingsFolderName);

    public static string ManagedDir() => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        Constants.SettingsFolderName,
        "ownapi");

    public static string PidPath() => Path.Combine(AppDataDir(), "ownapi.pid");

    public static string LogPath() => Path.Combine(AppDataDir(), "logs", "ownapi.log");

    private const string EmbeddedPrefix = "XNGPad.Core.OwnApi.";

    public static string ResolveDir(AppSettings settings)
    {
        if (!string.IsNullOrWhiteSpace(settings.OwnApiDir))
            return settings.OwnApiDir.Trim();
        // The bridge source is embedded into XNGPad; always deploy to the
        // managed folder unless the user explicitly chose another one.
        return ManagedDir();
    }

    public static bool HasEmbeddedSource() =>
        typeof(DeepSeekBridgeService).Assembly
            .GetManifestResourceNames()
            .Any(n => n.StartsWith(EmbeddedPrefix, StringComparison.Ordinal));

    /// <summary>
    /// Extracts the embedded OwnApi sources (app/, login.py, requirements.txt,
    /// env template, frontend) into <paramref name="dest"/>.
    /// </summary>
    public static int ExtractEmbeddedSource(string dest)
    {
        var assembly = typeof(DeepSeekBridgeService).Assembly;
        var names = assembly.GetManifestResourceNames()
            .Where(n => n.StartsWith(EmbeddedPrefix, StringComparison.Ordinal))
            .OrderBy(n => n, StringComparer.Ordinal)
            .ToList();
        if (names.Count == 0)
            return 0;

        Directory.CreateDirectory(dest);
        var count = 0;
        foreach (var name in names)
        {
            var rel = name[EmbeddedPrefix.Length..];
            string targetRel;
            if (rel == "env.example")
                targetRel = ".env.example";
            else if (rel.StartsWith("app.", StringComparison.Ordinal))
                targetRel = "app\\" + rel[4..];
            else if (rel.StartsWith("frontend.", StringComparison.Ordinal))
                targetRel = "frontend\\" + rel[9..];
            else
                targetRel = rel;

            var target = Path.Combine(dest, targetRel);
            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            using var stream = assembly.GetManifestResourceStream(name);
            if (stream == null)
                continue;
            using var file = File.Create(target);
            stream.CopyTo(file);
            count++;
        }

        return count;
    }

    public static string? ResolveSourceDir(AppSettings settings)
    {
        if (!string.IsNullOrWhiteSpace(settings.OwnApiSourceDir))
        {
            var configured = settings.OwnApiSourceDir.Trim();
            return HasSource(configured) ? configured : null;
        }

        foreach (var candidate in KnownSourceDirs())
        {
            if (HasSource(candidate))
                return candidate;
        }

        return null;
    }

    public static bool HasSource(string dir) => File.Exists(Path.Combine(dir, "app", "main.py"));

    private static IEnumerable<string> KnownSourceDirs()
    {
        yield return @"C:\APPs\DeepSeek-Api-Free-main";
        yield return Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
            "Desktop", "projects", "DeepSeek-Api-Free-main");
        yield return Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
            "projects", "DeepSeek-Api-Free-main");
    }

    public static string VenvPython(string dir) => Path.Combine(dir, ".venv", "Scripts", "python.exe");

    public static bool IsDeployed(string dir) =>
        HasSource(dir)
        && File.Exists(VenvPython(dir))
        && File.Exists(Path.Combine(dir, ".venv", ".ownapi-setup-complete"));

    public async Task<bool> IsRunningAsync(int port, CancellationToken ct = default)
    {
        try
        {
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            cts.CancelAfter(TimeSpan.FromSeconds(3));
            using var resp = await _localHttp.GetAsync($"http://127.0.0.1:{port}/healthz", cts.Token).ConfigureAwait(false);
            return resp.IsSuccessStatusCode;
        }
        catch
        {
            return false;
        }
    }

    public async Task<DeepSeekStatus> GetStatusAsync(AppSettings settings, CancellationToken ct = default)
    {
        var dir = ResolveDir(settings);
        var port = settings.ResolvedOwnApiPort();
        var deployed = IsDeployed(dir);
        var running = deployed && await IsRunningAsync(port, ct).ConfigureAwait(false);
        return new DeepSeekStatus(deployed, running, dir, port);
    }

    public async Task<string> EnsureDeployedAsync(
        AppSettings settings,
        IProgress<string>? progress = null,
        CancellationToken ct = default)
    {
        var dir = ResolveDir(settings);
        var explicitSource = !string.IsNullOrWhiteSpace(settings.OwnApiSourceDir)
            ? ResolveSourceDir(settings)
            : null;
        if (explicitSource != null)
        {
            if (!string.Equals(Path.GetFullPath(explicitSource), Path.GetFullPath(dir), StringComparison.OrdinalIgnoreCase))
            {
                progress?.Report("BusyOwnApiCopy");
                CopyTree(explicitSource, dir);
            }
        }
        else if (HasEmbeddedSource())
        {
            // Always refresh the app-managed copy so fixes to the embedded
            // OwnApi code reach existing installations. The profile (.env,
            // pw_profile, cookies) is not part of the embedded resources.
            progress?.Report("BusyOwnApiCopy");
            ExtractEmbeddedSource(dir);
        }
        else
        {
            var source = ResolveSourceDir(settings)
                ?? throw new XNGPadException("ErrorOwnApiSourceMissing");
            if (!string.Equals(Path.GetFullPath(source), Path.GetFullPath(dir), StringComparison.OrdinalIgnoreCase))
            {
                progress?.Report("BusyOwnApiCopy");
                CopyTree(source, dir);
            }
        }

        if (!HasSource(dir))
            throw new XNGPadException("ErrorOwnApiSourceMissing");

        var py = InstallService.FindPython312();
        if (py == null)
        {
            progress?.Report("BusyOwnApiPython");
            await _install.InstallPythonAsync(ct).ConfigureAwait(false);
            py = InstallService.FindPython312()
                ?? throw new XNGPadException("ErrorPythonMissing");
        }

        var venv = Path.Combine(dir, ".venv");
        var venvPy = VenvPython(dir);
        if (!File.Exists(venvPy))
        {
            progress?.Report("BusyOwnApiVenv");
            var created = await _runner.RunAsync(
                py,
                ["-m", "venv", venv],
                SetupTimeout,
                ct).ConfigureAwait(false);
            if (!File.Exists(venvPy))
                throw new XNGPadException("ErrorOwnApiVenv") { Detail = DockerError.ShortMessage(created.Combined) };
        }

        var check = await _runner.RunAsync(
            venvPy,
            ["-c", "import encodings"],
            TimeSpan.FromSeconds(30),
            ct).ConfigureAwait(false);
        if (!check.Success)
            throw new XNGPadException("ErrorOwnApiVenv") { Detail = DockerError.ShortMessage(check.Combined) };

        var stamp = Path.Combine(venv, ".ownapi-setup-complete");
        if (!File.Exists(stamp))
        {
            progress?.Report("BusyOwnApiDeps");
            var requirements = Path.Combine(dir, "requirements.txt");
            var pip = await _runner.RunAsync(
                venvPy,
                ["-m", "pip", "install", "-r", requirements],
                SetupTimeout,
                ct).ConfigureAwait(false);
            if (!pip.Success)
                throw new XNGPadException("ErrorOwnApiDeps") { Detail = DockerError.ShortMessage(pip.Combined) };

            progress?.Report("BusyOwnApiBrowser");
            var browser = await _runner.RunAsync(
                venvPy,
                ["-m", "patchright", "install", "chromium"],
                SetupTimeout,
                ct).ConfigureAwait(false);
            if (!browser.Success)
                throw new XNGPadException("ErrorOwnApiBrowser") { Detail = DockerError.ShortMessage(browser.Combined) };

            await File.WriteAllTextAsync(stamp, "Setup complete", ct).ConfigureAwait(false);
        }

        EnsureEnvFile(dir, settings.ResolvedOwnApiPort());
        return dir;
    }

    public static void EnsureEnvFile(string dir, int port)
    {
        var envPath = Path.Combine(dir, ".env");
        var examplePath = Path.Combine(dir, ".env.example");
        string text;
        if (File.Exists(envPath))
            text = File.ReadAllText(envPath, Encoding.UTF8);
        else if (File.Exists(examplePath))
            text = File.ReadAllText(examplePath, Encoding.UTF8);
        else
            text = "";

        text = SetEnvText(text, "HEADLESS", "true");
        text = SetEnvText(text, "MEMORY_MODE", "client");
        text = SetEnvText(text, "HOST", "127.0.0.1");
        text = SetEnvText(text, "PORT", port.ToString());
        if (string.IsNullOrWhiteSpace(ReadEnvText(text, "USER_AGENT")))
            text = SetEnvText(text, "USER_AGENT", "\"" + DefaultUserAgent + "\"");
        if (string.IsNullOrWhiteSpace(ReadEnvText(text, "BROWSER_BACKEND")))
            text = SetEnvText(text, "BROWSER_BACKEND", "patchright");
        if (!text.EndsWith('\n'))
            text += Environment.NewLine;

        File.WriteAllText(envPath, text, new UTF8Encoding(false));
    }

    public static string? ReadEnvValue(string dir, string key)
    {
        var envPath = Path.Combine(dir, ".env");
        if (!File.Exists(envPath))
            return null;
        return ReadEnvText(File.ReadAllText(envPath, Encoding.UTF8), key);
    }

    public static void SetEnvValue(string dir, string key, string value)
    {
        var envPath = Path.Combine(dir, ".env");
        var text = File.Exists(envPath) ? File.ReadAllText(envPath, Encoding.UTF8) : "";
        text = SetEnvText(text, key, value.Replace("\r", "").Replace("\n", ""));
        if (!text.EndsWith('\n'))
            text += Environment.NewLine;
        File.WriteAllText(envPath, text, new UTF8Encoding(false));
    }

    public static string ReadEnvText(string text, string key)
    {
        var match = Regex.Match(text, $@"(?m)^[ \t]*{Regex.Escape(key)}[ \t]*=(.*)$");
        if (!match.Success)
            return "";
        var value = match.Groups[1].Value.Trim();
        if (value.Length >= 2 && ((value[0] == '"' && value[^1] == '"') || (value[0] == '\'' && value[^1] == '\'')))
            value = value[1..^1];
        return value;
    }

    public static string SetEnvText(string text, string key, string value)
    {
        var pattern = $@"(?m)^[ \t]*{Regex.Escape(key)}[ \t]*=.*$";
        var line = $"{key}={value}";
        if (Regex.IsMatch(text, pattern))
            return Regex.Replace(text, pattern, _ => line);
        if (text.Length > 0 && !text.EndsWith('\n'))
            text += Environment.NewLine;
        return text + line + Environment.NewLine;
    }

    public async Task<ProcessResult> LoginAsync(AppSettings settings, CancellationToken ct = default)
    {
        // The running bridge keeps its own browser on the same profile
        // (pw_profile). A second browser cannot open a locked profile, so
        // the bridge is stopped first; the caller starts it again afterwards.
        await StopAsync(ct, settings).ConfigureAwait(false);
        var dir = await EnsureDeployedAsync(settings, null, ct).ConfigureAwait(false);
        var py = VenvPython(dir);
        // login.py resolves the browser profile (./pw_profile) relative to the
        // working directory, so it must run from the deployed OwnApi folder.
        return await _runner.RunAsync(py, ["login.py"], LoginTimeout, ct, workingDirectory: dir).ConfigureAwait(false);
    }

    public async Task<bool> StartAsync(
        AppSettings settings,
        IProgress<string>? progress = null,
        CancellationToken ct = default)
    {
        var port = settings.ResolvedOwnApiPort();
        if (await IsRunningAsync(port, ct).ConfigureAwait(false))
            return true;

        var dir = await EnsureDeployedAsync(settings, progress, ct).ConfigureAwait(false);
        EnsureEnvFile(dir, port);
        var py = VenvPython(dir);
        Directory.CreateDirectory(Path.GetDirectoryName(LogPath())!);
        AppendLog(LogPath(), $"[{DateTime.Now:yyyy-MM-dd HH:mm:ss}] starting OwnApi on 127.0.0.1:{port}");

        var psi = new ProcessStartInfo
        {
            FileName = Path.Combine(Environment.SystemDirectory, "cmd.exe"),
            Arguments = $"/d /s /c \"\"{py}\" -m uvicorn app.main:app --host 127.0.0.1 --port {port} >> \"{LogPath()}\" 2>&1\"",
            WorkingDirectory = dir,
            UseShellExecute = false,
            CreateNoWindow = true
        };
        psi.Environment["HEADLESS"] = "true";
        psi.Environment["MEMORY_MODE"] = "client";
        psi.Environment["PYTHONUTF8"] = "1";
        psi.Environment["PYTHONIOENCODING"] = "utf-8";
        ProxyConfig.ApplyToStartInfo(psi, settings);

        using var proc = Process.Start(psi) ?? throw new XNGPadException("ErrorOwnApiStart");
        try
        {
            File.WriteAllText(PidPath(), proc.Id.ToString());
        }
        catch (IOException)
        {
        }

        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(90);
        while (DateTime.UtcNow < deadline)
        {
            ct.ThrowIfCancellationRequested();
            if (await IsRunningAsync(port, ct).ConfigureAwait(false))
                return true;
            if (proc.HasExited && proc.ExitCode != 0)
                break;
            await Task.Delay(1000, ct).ConfigureAwait(false);
        }

        throw new XNGPadException("ErrorOwnApiStart");
    }

    public async Task<bool> StopAsync(CancellationToken ct = default, AppSettings? settings = null)
    {
        var stopped = ProcessCleanup.KillFromPidFile(PidPath());

        // The pid file may point to the cmd wrapper (or be stale) while the
        // actual uvicorn/patchright children keep running. Kill by listener
        // port and by module path as well.
        var port = settings?.ResolvedOwnApiPort() ?? DefaultPort;
        if (ProcessCleanup.KillListeners(port) > 0)
            stopped = true;

        var dirs = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (settings != null)
            dirs.Add(ResolveDir(settings));
        dirs.Add(ManagedDir());
        foreach (var known in KnownSourceDirs())
            dirs.Add(known);
        foreach (var dir in dirs)
        {
            if (ProcessCleanup.KillByModulePath(dir, "node") > 0)
                stopped = true;
        }

        try
        {
            if (File.Exists(PidPath()))
                File.Delete(PidPath());
        }
        catch (IOException)
        {
        }

        await Task.CompletedTask.ConfigureAwait(false);
        return stopped;
    }

    public string ConnectProvider(AppSettings settings, OpenCodeService opencode, string openCodePath)
    {
        var port = settings.ResolvedOwnApiPort();
        var dir = ResolveDir(settings);
        var apiKey = ReadEnvValue(dir, "API_KEY");
        return opencode.ConnectDeepSeekProvider(
            openCodePath,
            port,
            string.IsNullOrWhiteSpace(apiKey) ? null : apiKey.Trim());
    }

    private static void AppendLog(string path, string line)
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.AppendAllText(path, line + Environment.NewLine, new UTF8Encoding(false));
        }
        catch (IOException)
        {
        }
    }

    private static void CopyTree(string source, string dest)
    {
        Directory.CreateDirectory(dest);
        var skipDirs = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            ".venv", "venv", "pw_profile", "data", "__pycache__", ".git", "node_modules", ".idea", ".vscode"
        };
        var skipFiles = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "cookies.txt", ".env", "profiles.json", "sessions.sqlite3"
        };

        foreach (var file in Directory.EnumerateFiles(source))
        {
            var name = Path.GetFileName(file);
            if (skipFiles.Contains(name))
                continue;
            File.Copy(file, Path.Combine(dest, name), overwrite: true);
        }

        foreach (var sub in Directory.EnumerateDirectories(source))
        {
            var name = Path.GetFileName(sub);
            if (skipDirs.Contains(name))
                continue;
            CopyTree(sub, Path.Combine(dest, name));
        }
    }
}
