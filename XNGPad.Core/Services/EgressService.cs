using System.Diagnostics;
using System.Net.Http;
using System.Reflection;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using XNGPad.Core.Models;

namespace XNGPad.Core.Services;

public sealed record PhoneTrafficStatus(
    string Day,
    long Tx,
    long Rx,
    long Total,
    long LimitBytes,
    int Percent,
    bool Warn,
    bool Exceeded);

public sealed record EgressStatus(
    bool Running,
    string Current,
    string CurrentIp,
    int Entries,
    int Proxies,
    int Blacklisted,
    int RotateCount,
    string Message,
    IReadOnlyList<string>? Events = null,
    PhoneTrafficStatus? PhoneTraffic = null,
    long LastRotate = 0,
    int TorBootstrap = -1,
    IReadOnlyList<string>? RotateLog = null,
    bool GuardAutoRotate = true,
    bool GuardAutoContinue = true,
    string GuardLastEvent = "",
    string GuardModel = "",
    string PreferredExit = "",
    string ExitStats = "",
    int HourlyRotations = 0,
    int MaxRotationsPerHour = 0);

/// <summary>
/// Manages the Python egress sidecar: a loopback HTTP proxy with a swappable
/// upstream exit (WARP/Tor/free proxy lists).  OpenCode and OwnApi are pointed
/// at the sidecar through <see cref="ProxyConfig"/>.
/// </summary>
public sealed class EgressService
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        PropertyNameCaseInsensitive = true
    };

    private static readonly HttpClient ControlHttp = CreateHttpClient();

    private readonly InstallService? _install;
    private Process? _process;

    public EgressService(InstallService? install = null)
    {
        _install = install;
    }

    public static IReadOnlyList<string> DefaultProxyListUrls { get; } =
    [
        "https://api.proxyscrape.com/v4/free-proxy-list/get?request=display_proxies&protocol=socks5&proxy_format=protocolipport&format=text",
        "https://api.proxyscrape.com/v4/free-proxy-list/get?request=display_proxies&protocol=http&proxy_format=protocolipport&format=text",
        "https://proxylist.geonode.com/api/proxy-list?limit=100&page=1&sort_by=lastChecked&sort_type=desc&protocols=socks5"
    ];

    public static string? FindWarpCli()
    {
        var candidates = new[]
        {
            Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),
                "Cloudflare", "Cloudflare WARP", "warp-cli.exe"),
            Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86),
                "Cloudflare", "Cloudflare WARP", "warp-cli.exe")
        };
        return candidates.FirstOrDefault(File.Exists);
    }

    public static string DefaultWarpCommand()
    {
        var cli = FindWarpCli();
        if (string.IsNullOrEmpty(cli))
            return "";
        return $"\"{cli}\" disconnect && \"{cli}\" connect";
    }

    public static string ManagedDir() => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        Constants.SettingsFolderName,
        "egress");

    public static string AppDataDir() => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
        Constants.SettingsFolderName);

    public static string ConfigPath() => Path.Combine(AppDataDir(), "egress.json");

    public static string TokenPath() => Path.Combine(AppDataDir(), "egress.token");

    public static string LogPath() => Path.Combine(AppDataDir(), "logs", "egress.log");

    public static string PidPath() => Path.Combine(AppDataDir(), "egress.pid");

    public static string StateDir() => Path.Combine(AppDataDir(), "egress-state");

    public static string ScriptPath() => Path.Combine(ManagedDir(), "xngpad_egress.py");

    public static string OpenCodeLogPath() => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
        ".local", "share", "opencode", "log", "opencode.log");

    public static string? FindOpenCodeCli()
    {
        var candidates = new List<string>
        {
            Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "Programs", "@opencode-aidesktop", "opencode-cli.exe"),
            Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "opencode", "bin", "opencode.exe")
        };
        var installed = InstallService.FindOpenCode();
        if (!string.IsNullOrWhiteSpace(installed) && File.Exists(installed)
            && Path.GetFileName(installed).StartsWith("opencode", StringComparison.OrdinalIgnoreCase))
            candidates.Add(installed);
        return candidates.FirstOrDefault(File.Exists);
    }

    private static HttpClient CreateHttpClient()
    {
        var handler = new SocketsHttpHandler { UseProxy = false };
        return new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(90) };
    }

    public static string? FindPython()
    {
        return InstallService.FindPython312() ?? InstallService.FindPython();
    }

    /// <summary>Extracts embedded Python sources next to each other.</summary>
    public static string EnsureScripts()
    {
        var dir = ManagedDir();
        Directory.CreateDirectory(dir);
        var asm = typeof(EgressService).Assembly;
        foreach (var resource in asm.GetManifestResourceNames())
        {
            if (!resource.EndsWith(".py", StringComparison.OrdinalIgnoreCase))
                continue;
            var marker = resource.LastIndexOf(".Egress.", StringComparison.OrdinalIgnoreCase);
            if (marker < 0)
                continue;
            var fileName = resource[(marker + ".Egress.".Length)..];
            if (fileName.Length == 0 || fileName.Contains('/') || fileName.Contains('\\'))
                continue;
            using var stream = asm.GetManifestResourceStream(resource);
            if (stream == null)
                continue;
            var target = Path.Combine(dir, fileName);
            using var memory = new MemoryStream();
            stream.CopyTo(memory);
            var bytes = memory.ToArray();
            if (!File.Exists(target) || !File.ReadAllBytes(target).AsSpan().SequenceEqual(bytes))
                File.WriteAllBytes(target, bytes);
        }

        return Path.Combine(dir, "xngpad_egress.py");
    }

    private static string EnsureToken()
    {
        try
        {
            if (File.Exists(TokenPath()))
            {
                var existing = File.ReadAllText(TokenPath(), Encoding.UTF8).Trim();
                if (existing.Length >= 16)
                    return existing;
            }
        }
        catch
        {
            // fall through and create a new token
        }

        var token = Guid.NewGuid().ToString("N");
        Directory.CreateDirectory(Path.GetDirectoryName(TokenPath())!);
        File.WriteAllText(TokenPath(), token, new UTF8Encoding(false));
        return token;
    }

    public static string? FindAdb()
    {
        var candidates = new List<string>();
        foreach (var env in new[]
                 {
                     Environment.GetEnvironmentVariable("ANDROID_HOME"),
                     Environment.GetEnvironmentVariable("ANDROID_SDK_ROOT")
                 })
        {
            if (!string.IsNullOrWhiteSpace(env))
                candidates.Add(Path.Combine(env, "platform-tools", "adb.exe"));
        }

        candidates.Add(@"C:\Android\Sdk\platform-tools\adb.exe");
        candidates.Add(Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "Android", "Sdk", "platform-tools", "adb.exe"));
        return candidates.FirstOrDefault(File.Exists);
    }

    /// <summary>
    /// Finds the IPv4 address and interface index of the USB tethering
    /// adapter (RNDIS) so the phone exit can bind its sockets to it.
    /// </summary>
    public static (string LocalIp, int IfIndex) DetectPhoneAdapter()
    {
        try
        {
            foreach (var nic in System.Net.NetworkInformation.NetworkInterface.GetAllNetworkInterfaces())
            {
                if (nic.OperationalStatus != System.Net.NetworkInformation.OperationalStatus.Up)
                    continue;
                var text = (nic.Name + " " + nic.Description).ToLowerInvariant();
                if (!text.Contains("rndis") && !text.Contains("remote ndis") && !text.Contains("usb tethering"))
                    continue;
                var props = nic.GetIPProperties();
                var ip = props.UnicastAddresses
                    .Select(a => a.Address)
                    .FirstOrDefault(a => a.AddressFamily == System.Net.Sockets.AddressFamily.InterNetwork
                                         && !a.ToString().StartsWith("169.254.", StringComparison.Ordinal));
                if (ip == null)
                    continue;
                var index = props.GetIPv4Properties()?.Index ?? 0;
                return (ip.ToString(), index);
            }
        }
        catch
        {
            // no adapter
        }

        return ("", 0);
    }

    private static readonly string[] KnownExitOrder = ["phone", "warp", "tor", "proxies"];

    public static List<string> NormalizeExitOrder(IEnumerable<string>? order)
    {
        var result = new List<string>();
        foreach (var raw in order ?? [])
        {
            var token = (raw ?? "").Trim().ToLowerInvariant();
            if (KnownExitOrder.Contains(token) && !result.Contains(token))
                result.Add(token);
        }
        if (result.Count == 0)
            result.AddRange(KnownExitOrder);
        return result;
    }

    public static string NormalizeExitOrderText(string? text)
    {
        var items = (text ?? "").Split([',', ';', ' ', '\t', '\r', '\n'],
            StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        return string.Join(", ", NormalizeExitOrder(items));
    }

    /// <summary>
    /// Raises the RNDIS adapter metric so Windows keeps the wired adapter as
    /// the default route while the phone exit stays bound to RNDIS. The system
    /// route itself is never changed; only the preference is configured.
    /// </summary>
    public static async Task ApplyPhoneAdapterMetricAsync(AppSettings settings)
    {
        if (!settings.EgressPhoneEnabled || !settings.EgressPreferWiredForSystem)
            return;
        var (_, index) = DetectPhoneAdapter();
        if (index <= 0)
            return;
        var metric = Math.Clamp(settings.EgressPhoneInterfaceMetric, 1, 9999);
        try
        {
            var psi = new ProcessStartInfo
            {
                FileName = "powershell.exe",
                Arguments = $"-NoProfile -NonInteractive -Command \"Set-NetIPInterface -InterfaceIndex {index} -InterfaceMetric {metric} -ErrorAction Stop\"",
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true
            };
            using var proc = Process.Start(psi);
            if (proc == null)
                return;
            var wait = Task.Run(() => proc.WaitForExit(15000));
            if (await Task.WhenAny(wait, Task.Delay(16000)).ConfigureAwait(false) != wait || !proc.HasExited)
                proc.Kill(entireProcessTree: true);
        }
        catch
        {
            // Not elevated or adapter gone; the phone exit still binds explicitly.
        }
    }

    public static string BuildConfigJson(AppSettings settings, string token)
    {
        var proxies = new JsonArray();
        foreach (var proxy in (settings.EgressProxies ?? []).Select(x => x.Trim()).Where(x => x.Length > 0))
            proxies.Add(proxy);

        var urls = new JsonArray();
        var configuredUrls = (settings.EgressProxyListUrls ?? []).Select(x => x.Trim()).Where(x => x.Length > 0).ToList();
        foreach (var url in configuredUrls.Count > 0 ? configuredUrls : DefaultProxyListUrls.ToList())
            urls.Add(url);

        var phoneIp = (settings.EgressPhoneLocalIp ?? "").Trim();
        var phoneIndex = 0;
        if (phoneIp.Length == 0)
        {
            var (detectedIp, detectedIndex) = DetectPhoneAdapter();
            phoneIp = detectedIp;
            phoneIndex = detectedIndex;
        }
        else
        {
            phoneIndex = DetectPhoneAdapter().IfIndex;
        }

        var phone = new JsonObject
        {
            ["enabled"] = settings.EgressPhoneEnabled,
            ["adb_path"] = !string.IsNullOrWhiteSpace(settings.EgressPhoneAdbPath)
                ? settings.EgressPhoneAdbPath.Trim()
                : FindAdb() ?? "adb",
            ["serial"] = (settings.EgressPhoneSerial ?? "").Trim(),
            ["local_ip"] = phoneIp,
            ["if_index"] = phoneIndex,
            ["offline_seconds"] = Math.Clamp(settings.EgressPhoneOfflineSeconds, 2, 30),
            ["online_timeout"] = Math.Clamp(settings.EgressPhoneOnlineTimeoutSeconds, 10, 180),
            ["airplane_toggle"] = true,
            ["limit_bytes"] = (long)Math.Max(0, settings.EgressPhoneDailyLimitMb) * 1024L * 1024L,
            ["warn_percent"] = 80
        };

        var exitOrder = new JsonArray();
        foreach (var label in NormalizeExitOrder(settings.EgressExitOrder))
            exitOrder.Add(label);

        var root = new JsonObject
        {
            ["exit_order"] = exitOrder,
            ["listen_host"] = "127.0.0.1",
            ["listen_port"] = settings.ResolvedEgressPort(),
            ["control_port"] = settings.ResolvedEgressControlPort(),
            ["control_token"] = token,
            ["proxies"] = proxies,
            ["proxy_list_urls"] = urls,
            ["refresh_on_start"] = configuredUrls.Count == 0,
            ["verify_on_start"] = true,
            ["default_proxy_scheme"] = "socks5",
            ["use_tor"] = !string.IsNullOrWhiteSpace(settings.EgressTorSocks),
            ["tor_socks"] = settings.EgressTorSocks ?? "",
            ["warp_socks"] = settings.EgressWarpSocks ?? "",
            ["warp_command"] = !string.IsNullOrWhiteSpace(settings.EgressWarpCommand)
                ? settings.EgressWarpCommand
                : DefaultWarpCommand(),
            ["phone"] = phone,
            ["health_check_seconds"] = Math.Clamp(settings.EgressHealthCheckSeconds, 0, 3600),
            ["verify_urls"] = new JsonArray("https://api.ipify.org?format=json", "https://ifconfig.me/ip"),
            ["verify_timeout"] = 12,
            ["max_rotate_attempts"] = 8,
            ["tor_control_port"] = TorControlPort(
                TryParseHostPort(settings.EgressTorSocks, out _, out var torSocksPort) ? torSocksPort : 9050),
            ["tor_wait_seconds"] = 25,
            ["guard_dedupe_seconds"] = 20,
            ["opencode_model"] = ResolveContinueModel(settings),
            ["opencode_agent"] = (settings.EgressContinueAgent ?? "").Trim(),
            ["preferred_exit"] = NormalizePreferredExit(settings.EgressPreferredExit),
            ["rotate_interval_seconds"] = Math.Clamp(settings.EgressRotateIntervalMinutes, 0, 1440) * 60,
            ["max_rotations_per_hour"] = Math.Clamp(settings.EgressMaxRotationsPerHour, 0, 1000),
            ["watch_logs"] = new JsonArray(OpenCodeLogPath(), DeepSeekBridgeService.LogPath()),
            ["opencode_cli"] = FindOpenCodeCli() ?? "",
            ["opencode_cwd"] = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
            ["auto_rotate"] = settings.EgressAutoRotate,
            ["auto_continue"] = settings.EgressAutoContinue,
            ["guard_poll_seconds"] = 5,
            ["guard_cooldown_seconds"] = 60,
            ["max_continue_attempts"] = 3,
            ["continue_window_seconds"] = 900,
            ["continue_timeout_seconds"] = 240
        };
        return root.ToJsonString(JsonOptions);
    }

    /// <summary>
    /// Asks an external IP service through the local egress proxy. Returns the
    /// seen IP or an empty string when the proxy does not pass HTTPS traffic.
    /// </summary>
    public static async Task<string> TestProxyAsync(AppSettings settings, CancellationToken ct = default)
    {
        try
        {
            var handler = new SocketsHttpHandler
            {
                Proxy = new System.Net.WebProxy($"http://127.0.0.1:{settings.ResolvedEgressPort()}"),
                UseProxy = true,
                ConnectTimeout = TimeSpan.FromSeconds(12)
            };
            using var client = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(20) };
            var text = await client.GetStringAsync("https://api.ipify.org?format=json", ct).ConfigureAwait(false);
            using var doc = JsonDocument.Parse(text);
            return doc.RootElement.TryGetProperty("ip", out var ip) ? ip.GetString() ?? "" : "";
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return "";
        }
    }

    public async Task<bool> IsRunningAsync(AppSettings settings, CancellationToken ct = default)
    {
        var status = await GetStatusAsync(settings, ct).ConfigureAwait(false);
        return status.Running;
    }

    public async Task<bool> SetPreferredExitAsync(AppSettings settings, string exit, CancellationToken ct = default)
    {
        try
        {
            var value = NormalizePreferredExit(exit);
            using var resp = await ControlHttp.PostAsync(
                $"{ControlBase(settings)}/preferred?token={Uri.EscapeDataString(ReadToken())}&exit={Uri.EscapeDataString(value)}",
                content: null,
                ct).ConfigureAwait(false);
            return resp.IsSuccessStatusCode;
        }
        catch
        {
            return false;
        }
    }

    public async Task<bool> ClearGuardEventsAsync(AppSettings settings, CancellationToken ct = default)
    {
        try
        {
            using var resp = await ControlHttp.PostAsync(
                $"{ControlBase(settings)}/guard/clear?token={Uri.EscapeDataString(ReadToken())}",
                content: null,
                ct).ConfigureAwait(false);
            return resp.IsSuccessStatusCode;
        }
        catch
        {
            return false;
        }
    }

    public async Task<EgressStatus> GetStatusAsync(AppSettings settings, CancellationToken ct = default)
    {
        var token = ReadToken();
        var url = $"{ControlBase(settings)}/status?token={Uri.EscapeDataString(token)}";
        try
        {
            using var resp = await ControlHttp.GetAsync(url, ct).ConfigureAwait(false);
            if (!resp.IsSuccessStatusCode)
                return NotRunning($"HTTP {(int)resp.StatusCode}");
            var text = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
            using var doc = JsonDocument.Parse(text);
            var root = doc.RootElement;
            var events = new List<string>();
            if (root.TryGetProperty("events", out var eventsEl) && eventsEl.ValueKind == JsonValueKind.Array)
            {
                foreach (var item in eventsEl.EnumerateArray())
                {
                    if (item.ValueKind != JsonValueKind.Object)
                        continue;
                    var time = item.TryGetProperty("time", out var timeEl) && timeEl.TryGetInt64(out var ts) ? ts : 0;
                    var kind = Str(item, "kind");
                    var eventText = Str(item, "text");
                    var session = Str(item, "session");
                    var stamp = time > 0
                        ? DateTimeOffset.FromUnixTimeSeconds(time).ToLocalTime().ToString("HH:mm:ss")
                        : "";
                    var line = $"{stamp} [{kind}] {eventText}".Trim();
                    if (session.Length > 0)
                        line += $" ({session})";
                    events.Add(line);
                }
            }
            events.Reverse();
            PhoneTrafficStatus? phoneTraffic = null;
            if (root.TryGetProperty("phone_traffic", out var pt) && pt.ValueKind == JsonValueKind.Object)
            {
                phoneTraffic = new PhoneTrafficStatus(
                    Str(pt, "day"),
                    Long(pt, "tx"),
                    Long(pt, "rx"),
                    Long(pt, "total"),
                    Long(pt, "limit_bytes"),
                    Int(pt, "percent"),
                    Bool(pt, "warn"),
                    Bool(pt, "exceeded"));
            }
            var rotateLog = new List<string>();
            if (root.TryGetProperty("rotate_history", out var hist) && hist.ValueKind == JsonValueKind.Array)
            {
                var rows = new List<string>();
                foreach (var item in hist.EnumerateArray())
                {
                    if (item.ValueKind != JsonValueKind.Object)
                        continue;
                    var ts = item.TryGetProperty("time", out var timeEl2) && timeEl2.TryGetInt64(out var tsv) ? tsv : 0;
                    var stamp2 = ts > 0 ? DateTimeOffset.FromUnixTimeSeconds(ts).ToLocalTime().ToString("HH:mm") : "";
                    var exit = Str(item, "exit");
                    var from = Str(item, "from");
                    var to = Str(item, "to");
                    rows.Add($"{stamp2} {exit}: {(from.Length > 0 ? from : "?")} → {to}".Trim());
                }
                rows.Reverse();
                rotateLog.AddRange(rows);
            }
            var guardAutoRotate = true;
            var guardAutoContinue = true;
            var guardLastEvent = "";
            var guardModel = "";
            if (root.TryGetProperty("guard", out var guardEl) && guardEl.ValueKind == JsonValueKind.Object)
            {
                if (guardEl.TryGetProperty("auto_rotate", out var ar) && ar.ValueKind is JsonValueKind.True or JsonValueKind.False)
                    guardAutoRotate = ar.GetBoolean();
                if (guardEl.TryGetProperty("auto_continue", out var ac) && ac.ValueKind is JsonValueKind.True or JsonValueKind.False)
                    guardAutoContinue = ac.GetBoolean();
                if (guardEl.TryGetProperty("model", out var gm) && gm.ValueKind == JsonValueKind.String)
                    guardModel = gm.GetString() ?? "";
                if (guardEl.TryGetProperty("last_event", out var le) && le.ValueKind == JsonValueKind.Object)
                {
                    var leTime = le.TryGetProperty("time", out var lt) && lt.TryGetInt64(out var ltv) ? ltv : 0;
                    guardLastEvent = Str(le, "text");
                    if (leTime > 0)
                        guardLastEvent = DateTimeOffset.FromUnixTimeSeconds(leTime).ToLocalTime().ToString("HH:mm:ss") + " " + guardLastEvent;
                }
            }
            return new EgressStatus(
                true,
                Str(root, "current"),
                Str(root, "current_ip"),
                Int(root, "entries"),
                Int(root, "proxies"),
                Int(root, "blacklisted"),
                Int(root, "rotate_count"),
                "",
                events,
                phoneTraffic,
                Long(root, "last_rotate"),
                Int(root, "tor_bootstrap"),
                rotateLog,
                guardAutoRotate,
                guardAutoContinue,
                guardLastEvent,
                guardModel,
                Str(root, "preferred_exit"),
                FormatExitStats(root),
                Int(root, "hourly_rotations"),
                Int(root, "max_rotations_per_hour"));
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return NotRunning(ex.Message);
        }
    }

    private static EgressStatus NotRunning(string message) =>
        new(false, "", "", 0, 0, 0, 0, message, []);

    private static string ControlBase(AppSettings settings) =>
        $"http://127.0.0.1:{settings.ResolvedEgressControlPort()}";

    private static string ReadToken()
    {
        try
        {
            return File.Exists(TokenPath()) ? File.ReadAllText(TokenPath(), Encoding.UTF8).Trim() : "";
        }
        catch
        {
            return "";
        }
    }

    private static string Str(JsonElement root, string name) =>
        root.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() ?? "" : "";

    private static int Int(JsonElement root, string name) =>
        root.TryGetProperty(name, out var v) && v.TryGetInt32(out var n) ? n : 0;

    private static long Long(JsonElement root, string name) =>
        root.TryGetProperty(name, out var v) && v.TryGetInt64(out var n) ? n : 0;

    private static bool Bool(JsonElement root, string name) =>
        root.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.True;

    public async Task<bool> EnsureStartedAsync(
        AppSettings settings,
        IProgress<string>? progress = null,
        CancellationToken ct = default)
    {
        if (!settings.EgressEnabled)
            return false;

        if (await IsRunningAsync(settings, ct).ConfigureAwait(false))
            return true;

        var python = FindPython();
        if (python == null && _install != null)
        {
            progress?.Report("BusyEgressPython");
            await _install.InstallPythonAsync(ct).ConfigureAwait(false);
            python = FindPython();
        }

        if (python == null)
            throw new XNGPadException("ErrorPythonMissing");

        await ApplyPhoneAdapterMetricAsync(settings).ConfigureAwait(false);
        await EnsureWarpConnectedAsync(settings).ConfigureAwait(false);
        await EnsureTorStartedAsync(settings).ConfigureAwait(false);

        var script = EnsureScripts();
        var token = EnsureToken();
        Directory.CreateDirectory(Path.GetDirectoryName(ConfigPath())!);
        Directory.CreateDirectory(Path.GetDirectoryName(LogPath())!);
        Directory.CreateDirectory(StateDir());
        File.WriteAllText(ConfigPath(), BuildConfigJson(settings, token), new UTF8Encoding(false));
        AppendLog($"[{DateTime.Now:yyyy-MM-dd HH:mm:ss}] starting egress on 127.0.0.1:{settings.ResolvedEgressPort()}");

        var psi = new ProcessStartInfo
        {
            FileName = python,
            Arguments = $"-u \"{script}\" --config \"{ConfigPath()}\" --data-dir \"{StateDir()}\" --log-file \"{LogPath()}\"",
            WorkingDirectory = ManagedDir(),
            UseShellExecute = false,
            CreateNoWindow = true
        };
        foreach (var key in ProxyConfig.ManagedKeys)
            psi.Environment.Remove(key);

        var proc = Process.Start(psi) ?? throw new XNGPadException("ErrorEgressStart");
        _process = proc;
        try
        {
            File.WriteAllText(PidPath(), proc.Id.ToString());
        }
        catch
        {
            // best effort
        }

        var deadline = DateTime.UtcNow.AddSeconds(12);
        while (DateTime.UtcNow < deadline)
        {
            ct.ThrowIfCancellationRequested();
            if (await IsRunningAsync(settings, ct).ConfigureAwait(false))
                return true;
            if (proc.HasExited)
                break;
            await Task.Delay(250, ct).ConfigureAwait(false);
        }

        var detail = ReadLogTail();
        throw new XNGPadException("ErrorEgressStart") { Detail = detail };
    }

    public async Task<EgressStatus> RotateAsync(AppSettings settings, CancellationToken ct = default)
    {
        using var resp = await ControlHttp.PostAsync(
            $"{ControlBase(settings)}/rotate?token={Uri.EscapeDataString(ReadToken())}",
            content: null,
            ct).ConfigureAwait(false);
        var text = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
        var status = await GetStatusAsync(settings, ct).ConfigureAwait(false);
        if (!resp.IsSuccessStatusCode)
            return status with { Message = $"HTTP {(int)resp.StatusCode}" };
        try
        {
            using var doc = JsonDocument.Parse(text);
            var root = doc.RootElement;
            var ok = root.TryGetProperty("ok", out var okEl) && okEl.ValueKind == JsonValueKind.True;
            var message = Str(root, "message");
            if (ok && string.IsNullOrEmpty(message))
                message = $"switched to {Str(root, "current")}";
            return status with { Message = message };
        }
        catch
        {
            return status;
        }
    }

    public async Task<EgressStatus> RefreshAsync(AppSettings settings, CancellationToken ct = default)
    {
        using var resp = await ControlHttp.PostAsync(
            $"{ControlBase(settings)}/refresh?token={Uri.EscapeDataString(ReadToken())}",
            content: null,
            ct).ConfigureAwait(false);
        var status = await GetStatusAsync(settings, ct).ConfigureAwait(false);
        if (!resp.IsSuccessStatusCode)
            return status with { Message = $"HTTP {(int)resp.StatusCode}" };
        try
        {
            var text = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
            using var doc = JsonDocument.Parse(text);
            var added = Int(doc.RootElement, "added");
            return status with { Message = $"added {added}" };
        }
        catch
        {
            return status;
        }
    }

    public async Task StopAsync(AppSettings settings, CancellationToken ct = default)
    {
        try
        {
            using var resp = await ControlHttp.PostAsync(
                $"{ControlBase(settings)}/shutdown?token={Uri.EscapeDataString(ReadToken())}",
                content: null,
                ct).ConfigureAwait(false);
        }
        catch
        {
            // sidecar may already be gone
        }

        try
        {
            if (_process is { HasExited: false })
            {
                if (!_process.WaitForExit(1500))
                    _process.Kill(entireProcessTree: true);
            }
        }
        catch
        {
            // best effort
        }

        // Clean up leftovers even if this instance did not start the sidecar
        // (previous crash, stale pid file, another UI instance).
        ProcessCleanup.KillFromPidFile(PidPath());
        ProcessCleanup.KillListeners(settings.ResolvedEgressPort());
        ProcessCleanup.KillListeners(settings.ResolvedEgressControlPort());
        try
        {
            if (File.Exists(PidPath()))
                File.Delete(PidPath());
        }
        catch
        {
            // ignored
        }

        StopTor(settings);
        await DisconnectWarpAsync(settings).ConfigureAwait(false);
    }

    public static int TorControlPort(int socksPort) => socksPort == 9051 ? 9052 : 9051;

    /// <summary>Model used by the guard: explicit setting wins, otherwise opencode.json.</summary>
    public static string ResolveContinueModel(AppSettings settings)
    {
        var configured = (settings.EgressContinueModel ?? "").Trim();
        return configured.Length > 0 ? configured : ReadOpenCodeModel(settings);
    }

    public static string NormalizePreferredExit(string? value)
    {
        var text = (value ?? "").Trim().ToLowerInvariant();
        return text is "warp" or "tor" or "proxies" or "phone" ? text : "";
    }

    private static string FormatExitStats(JsonElement root)
    {
        if (!root.TryGetProperty("exit_stats", out var stats) || stats.ValueKind != JsonValueKind.Object)
            return "";
        var parts = new List<string>();
        foreach (var prop in stats.EnumerateObject())
        {
            if (prop.Value.ValueKind == JsonValueKind.Number && prop.Value.TryGetInt32(out var count))
                parts.Add($"{prop.Name}: {count}");
        }
        return string.Join(", ", parts);
    }

    /// <summary>Reads the default model from opencode.json so auto-continue keeps it.</summary>
    public static string ReadOpenCodeModel(AppSettings settings)
    {
        try
        {
            var path = string.IsNullOrWhiteSpace(settings.OpenCodeConfigPath)
                ? OpenCodeService.DefaultConfigPath
                : settings.OpenCodeConfigPath.Trim();
            if (!File.Exists(path))
                return "";
            using var doc = JsonDocument.Parse(File.ReadAllText(path, Encoding.UTF8));
            return doc.RootElement.TryGetProperty("model", out var m) && m.ValueKind == JsonValueKind.String
                ? (m.GetString() ?? "").Trim()
                : "";
        }
        catch
        {
            return "";
        }
    }

    /// <summary>Builds the torrc for the bundled Tor Expert Bundle.</summary>
    public static string BuildTorrc(AppSettings settings, int socksPort, out int controlPort)
    {
        var host = "127.0.0.1";
        if (TryParseHostPort(settings.EgressTorSocks, out var parsedHost, out _))
            host = parsedHost;
        controlPort = TorControlPort(socksPort);
        var root = TorRootDir();
        var dataDir = Path.Combine(AppDataDir(), "tor", "data");
        // Tor treats backslashes in quoted paths as escape sequences, so
        // Windows paths must be doubled in torrc.
        static string TorPath(string value) => value.Replace("\\", "\\\\");
        var lines = new List<string>
        {
            $"SocksPort {host}:{socksPort}",
            $"ControlPort 127.0.0.1:{controlPort}",
            "CookieAuthentication 0",
            $"DataDirectory \"{TorPath(dataDir)}\"",
            $"GeoIPFile \"{TorPath(Path.Combine(root, "data", "geoip"))}\"",
            $"GeoIPv6File \"{TorPath(Path.Combine(root, "data", "geoip6"))}\"",
            // Relative file name in WorkingDirectory (= tor root): Tor on
            // Windows rejects absolute quoted log paths.
            "Log notice file tor.log"
        };
        if (TryParseHostPort(settings.EgressWarpSocks, out var warpHost, out var warpPort))
            lines.Add($"Socks5Proxy {warpHost}:{warpPort}");
        return string.Join(Environment.NewLine, lines) + Environment.NewLine;
    }

    public static string TorRootDir() => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        Constants.SettingsFolderName,
        "tor");

    public static string? FindTorExe()
    {
        var bundled = Path.Combine(TorRootDir(), "tor", "tor.exe");
        return File.Exists(bundled) ? bundled : null;
    }

    public static string TorPidPath() => Path.Combine(AppDataDir(), "tor.pid");

    public static string TorConfigPath() => Path.Combine(AppDataDir(), "tor", "torrc");

    public static string TorLogPath() => Path.Combine(AppDataDir(), "logs", "tor.log");

    private static bool TryParseHostPort(string? value, out string host, out int port)
    {
        host = "";
        port = 0;
        var text = (value ?? "").Trim();
        if (text.Length == 0)
            return false;
        var scheme = text.IndexOf("://", StringComparison.Ordinal);
        if (scheme >= 0)
            text = text[(scheme + 3)..];
        var slash = text.IndexOf('/');
        if (slash >= 0)
            text = text[..slash];
        var at = text.LastIndexOf('@');
        if (at >= 0)
            text = text[(at + 1)..];
        var colon = text.LastIndexOf(':');
        if (colon <= 0 || colon + 1 >= text.Length)
            return false;
        host = text[..colon].Trim('[', ']');
        return host.Length > 0 && int.TryParse(text[(colon + 1)..], out port) && port is > 0 and <= 65535;
    }

    /// <summary>
    /// Starts the bundled Tor Expert Bundle when EgressTorSocks is set and no
    /// listener exists yet. Routes Tor through WARP when WARP proxy is set.
    /// </summary>
    public static async Task EnsureTorStartedAsync(AppSettings settings)
    {
        if (!TryParseHostPort(settings.EgressTorSocks, out var host, out var port))
            return;
        if (TcpPort.IsInUse(port))
            return;
        var exe = FindTorExe();
        if (exe == null)
            return;

        var root = TorRootDir();
        var dataDir = Path.Combine(AppDataDir(), "tor", "data");
        Directory.CreateDirectory(dataDir);
        Directory.CreateDirectory(Path.GetDirectoryName(TorConfigPath())!);
        Directory.CreateDirectory(Path.GetDirectoryName(TorLogPath())!);
        File.WriteAllText(TorConfigPath(), BuildTorrc(settings, port, out _), new UTF8Encoding(false));

        try
        {
            var psi = new ProcessStartInfo
            {
                FileName = exe,
                Arguments = $"-f \"{TorConfigPath()}\"",
                WorkingDirectory = root,
                UseShellExecute = false,
                CreateNoWindow = true
            };
            var proc = Process.Start(psi);
            if (proc == null)
                return;
            try
            {
                File.WriteAllText(TorPidPath(), proc.Id.ToString());
            }
            catch
            {
                // best effort
            }

            var deadline = DateTime.UtcNow.AddSeconds(15);
            while (DateTime.UtcNow < deadline)
            {
                if (TcpPort.IsInUse(port) || proc.HasExited)
                    break;
                await Task.Delay(250).ConfigureAwait(false);
            }
            // Tor opens its socks port before the circuit is built; give it a
            // short head start so the sidecar's first check does not fail.
            if (TcpPort.IsInUse(port))
                await Task.Delay(2500).ConfigureAwait(false);
        }
        catch
        {
            // Tor unavailable: egress can still use other exits
        }
    }

    public static void StopTor(AppSettings? settings = null)
    {
        ProcessCleanup.KillFromPidFile(TorPidPath());
        if (TryParseHostPort(settings?.EgressTorSocks, out _, out var port))
            ProcessCleanup.KillListeners(port);
        try
        {
            if (File.Exists(TorPidPath()))
                File.Delete(TorPidPath());
        }
        catch
        {
            // ignored
        }
    }

    /// <summary>
    /// Reconnects WARP in local proxy mode before starting the sidecar. StopAsync
    /// disconnects it on shutdown, so a fresh start must bring the tunnel up.
    /// </summary>
    public static async Task EnsureWarpConnectedAsync(AppSettings settings)
    {
        if (string.IsNullOrWhiteSpace(settings.EgressWarpSocks))
            return;
        var cli = FindWarpCli();
        if (cli == null)
            return;
        try
        {
            var psi = new ProcessStartInfo
            {
                FileName = cli,
                Arguments = "connect",
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true
            };
            using var proc = Process.Start(psi);
            if (proc == null)
                return;
            var wait = Task.Run(() => proc.WaitForExit(8000));
            await Task.WhenAny(wait, Task.Delay(9000)).ConfigureAwait(false);
            if (!proc.HasExited)
                proc.Kill(entireProcessTree: true);
            // Give the tunnel a moment to accept connections on the proxy port.
            await Task.Delay(1500).ConfigureAwait(false);
        }
        catch
        {
            // WARP not installed or service unavailable
        }
    }

    /// <summary>
    /// WARP in proxy mode stays connected independently of the sidecar, so
    /// stopping XNGPad must explicitly drop it; otherwise traffic keeps going
    /// through WARP with the UI closed.
    /// </summary>
    public static async Task DisconnectWarpAsync(AppSettings settings)
    {
        if (string.IsNullOrWhiteSpace(settings.EgressWarpSocks))
            return;
        var cli = FindWarpCli();
        if (cli == null)
            return;
        try
        {
            var psi = new ProcessStartInfo
            {
                FileName = cli,
                Arguments = "disconnect",
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true
            };
            using var proc = Process.Start(psi);
            if (proc == null)
                return;
            var wait = Task.Run(() => proc.WaitForExit(8000));
            if (await Task.WhenAny(wait, Task.Delay(9000)).ConfigureAwait(false) == wait && !proc.HasExited)
                proc.Kill(entireProcessTree: true);
        }
        catch
        {
            // WARP not installed or service unavailable
        }
    }

    internal const long MaxLogBytes = 5 * 1024 * 1024;

    public static void AppendLog(string path, string line, long maxBytes = MaxLogBytes)
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            if (File.Exists(path) && new FileInfo(path).Length >= maxBytes)
            {
                var backup = path + ".1";
                if (File.Exists(backup))
                    File.Delete(backup);
                File.Move(path, backup);
            }
            File.AppendAllText(path, LogRedaction.Redact(line) + Environment.NewLine, new UTF8Encoding(false));
        }
        catch
        {
            // ignored
        }
    }

    private static void AppendLog(string line) => AppendLog(LogPath(), line);

    private static string ReadLogTail()
    {
        try
        {
            if (!File.Exists(LogPath()))
                return "";
            var lines = File.ReadAllLines(LogPath(), Encoding.UTF8);
            return string.Join(Environment.NewLine, lines.TakeLast(8));
        }
        catch
        {
            return "";
        }
    }
}
