using System.Diagnostics;
using System.Text;
using System.Text.Json;
using XNGPad.Core.Models;

namespace XNGPad.Core.Services;

/// <summary>
/// Collects a shareable diagnostics report: ports, components, egress, MCP
/// list and the tail of the logs. Every line is passed through
/// <see cref="LogRedaction"/> so tokens never reach the report.
/// </summary>
public static class DiagnosticsService
{
    public static async Task<string> BuildReportAsync(
        AppSettings settings,
        EgressService egress,
        DeepSeekBridgeService deepseek,
        DockerService docker,
        OpenCodeService opencode,
        InstallService install,
        CancellationToken ct = default)
    {
        var sb = new StringBuilder();
        void Line(string text = "") => sb.AppendLine(text);

        Line("XNGPad diagnostics");
        Line("Version: " + UpdateService.CurrentVersion);
        Line("Time: " + DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss"));
        Line("OS: " + Environment.OSVersion.VersionString);
        Line("Language: " + SettingsService.ResolveLanguage(settings));
        Line();

        Line("== Ports ==");
        int[] ports =
        [
            settings.ResolvedEgressPort(),
            settings.ResolvedEgressControlPort(),
            settings.ResolvedOwnApiPort(),
            PortOf(settings.EgressWarpSocks, 40000),
            PortOf(settings.EgressTorSocks, 9050)
        ];
        var seen = new HashSet<int>();
        foreach (var port in ports)
        {
            if (port <= 0 || !seen.Add(port))
                continue;
            Line($"port {port}: {(TcpPort.IsInUse(port) ? "listening" : "free")}");
        }
        Line();

        Line("== Processes ==");
        foreach (var name in new[] { "XNGPad", "opencode-desktop", "OpenCode", "tor", "warp-svc" })
        {
            try
            {
                var count = Process.GetProcessesByName(name).Length;
                Line($"{name}: {count}");
            }
            catch (Exception ex)
            {
                Line($"{name}: error ({ex.GetType().Name})");
            }
        }
        Line();

        Line("== Components ==");
        Line("Python 3.12: " + (InstallService.FindPython312() != null || install.IsPythonInstalled() ? "found" : "missing"));
        Line("Node.js: " + (install.IsNodeInstalled() ? "found" : "missing"));
        Line("Docker CLI: " + (docker.IsInstalled() ? "found" : "missing"));
        try
        {
            Line("Docker daemon: " + (await docker.IsDaemonRunningAsync(ct).ConfigureAwait(false) ? "running" : "stopped"));
        }
        catch
        {
            Line("Docker daemon: unknown");
        }
        Line("OpenCode desktop: " + (InstallService.FindOpenCodeDesktop() ?? "missing"));
        var configPath = opencode.ResolvePath(settings.OpenCodeConfigPath);
        Line("OpenCode config: " + configPath + (File.Exists(configPath) ? " (exists)" : " (missing)"));
        if (File.Exists(configPath))
            Line("OpenCode DeepSeek provider: " + (opencode.HasDeepSeekProvider(configPath) ? "configured" : "not configured"));
        Line("WARP CLI: " + (File.Exists(@"C:\Program Files\Cloudflare\Cloudflare WARP\warp-cli.exe") ? "found" : "missing"));
        Line("Tor: " + (File.Exists(Path.Combine(EgressService.TorRootDir(), "tor.exe")) ? "found" : "missing"));
        Line();

        Line("== OwnApi / DeepSeek ==");
        try
        {
            var ds = await deepseek.GetStatusAsync(settings, ct).ConfigureAwait(false);
            Line($"deployed={ds.Deployed}, running={ds.Running}");
        }
        catch (Exception ex)
        {
            Line("status error: " + ex.Message);
        }
        Line();

        Line("== Egress ==");
        Line($"enabled={settings.EgressEnabled}, auto_rotate={settings.EgressAutoRotate}, auto_continue={settings.EgressAutoContinue}");
        Line("exit_order=" + string.Join(", ", settings.EgressExitOrder ?? []));
        if (settings.EgressEnabled)
        {
            try
            {
                var status = await egress.GetStatusAsync(settings, ct).ConfigureAwait(false);
                Line($"running={status.Running}, exit={status.Current}, ip={status.CurrentIp}, entries={status.Entries}, proxies={status.Proxies}, rotations={status.RotateCount}");
                Line($"tor_bootstrap={status.TorBootstrap}, guard_last={status.GuardLastEvent}");
            }
            catch (Exception ex)
            {
                Line("status error: " + ex.Message);
            }
        }
        Line();

        Line("== MCP (opencode.json) ==");
        try
        {
            var ids = opencode.ListMcpIds(configPath);
            Line(ids.Count == 0 ? "no MCP servers configured" : string.Join(", ", ids));
        }
        catch (Exception ex)
        {
            Line("list error: " + ex.Message);
        }
        Line();

        Line("== Log tails ==");
        AppendTail(sb, "app.log", Path.Combine(DeepSeekBridgeService.AppDataDir(), "logs", "app.log"), 20);
        AppendTail(sb, "egress.log", Path.Combine(DeepSeekBridgeService.AppDataDir(), "logs", "egress.log"), 25);

        return LogRedaction.Redact(sb.ToString());
    }

    private static int PortOf(string? hostPort, int fallback)
    {
        if (string.IsNullOrWhiteSpace(hostPort))
            return fallback;
        var idx = hostPort.LastIndexOf(':');
        if (idx >= 0 && int.TryParse(hostPort[(idx + 1)..].Trim(), out var port) && port is > 0 and <= 65535)
            return port;
        return fallback;
    }

    private static void AppendTail(StringBuilder sb, string title, string path, int lines)
    {
        sb.AppendLine("-- " + title + " --");
        try
        {
            if (!File.Exists(path))
            {
                sb.AppendLine("(missing)");
                return;
            }
            var tail = File.ReadLines(path).TakeLast(lines).ToArray();
            foreach (var line in tail)
                sb.AppendLine(line);
        }
        catch (Exception ex)
        {
            sb.AppendLine("(error: " + ex.Message + ")");
        }
        sb.AppendLine();
    }
}
