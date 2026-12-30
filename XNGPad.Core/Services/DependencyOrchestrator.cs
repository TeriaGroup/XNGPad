using XNGPad.Core.Models;

namespace XNGPad.Core.Services;

public sealed record DependencyReport(IReadOnlyList<string> Started, IReadOnlyList<string> Warnings);

/// <summary>
/// Starts everything the current OpenCode config depends on: OwnApi when the
/// deepseek-free provider is configured, Docker/SearXNG when their MCPs are on,
/// and helper runtimes for KOMPAS/Mathcad/MATLAB/Mermaid.
/// </summary>
public sealed class DependencyOrchestrator
{
    private readonly DockerService _docker;
    private readonly SearxngService _searxng;
    private readonly DeepSeekBridgeService _deepseek;
    private readonly OpenCodeService _opencode;
    private readonly InstallService _install;
    private readonly EgressService _egress;

    public DependencyOrchestrator(
        DockerService docker,
        SearxngService searxng,
        DeepSeekBridgeService deepseek,
        OpenCodeService opencode,
        InstallService install,
        EgressService? egress = null)
    {
        _docker = docker;
        _searxng = searxng;
        _deepseek = deepseek;
        _opencode = opencode;
        _install = install;
        _egress = egress ?? new EgressService(install);
    }

    public static bool StartOpenCodeProcess(string exe, AppSettings settings)
    {
        var psi = new System.Diagnostics.ProcessStartInfo
        {
            FileName = exe,
            WorkingDirectory = Path.GetDirectoryName(exe) ?? "",
            UseShellExecute = false
        };
        ProxyConfig.ApplyToStartInfo(psi, settings);
        return System.Diagnostics.Process.Start(psi) != null;
    }

    public async Task<DependencyReport> PrepareForOpenCodeAsync(
        AppSettings settings,
        IProgress<string>? progress = null,
        CancellationToken ct = default)
    {
        var started = new List<string>();
        var warnings = new List<string>();
        var path = _opencode.ResolvePath(settings.OpenCodeConfigPath);
        try
        {
            _opencode.RepairMcp(path);
            _opencode.ApplyProxyEnvironment(path, settings);
        }
        catch (Exception ex)
        {
            warnings.Add("OpenCode config: " + ex.Message);
        }

        if (settings.EgressEnabled)
        {
            try
            {
                if (await _egress.EnsureStartedAsync(settings, progress, ct).ConfigureAwait(false))
                    started.Add("Egress");
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex)
            {
                warnings.Add("Egress: " + ex.Message);
            }
        }

        var ids = new HashSet<string>(_opencode.ListEnabledMcpIds(path), StringComparer.OrdinalIgnoreCase);

        if (_opencode.HasDeepSeekProvider(path))
        {
            try
            {
                if (await _deepseek.StartAsync(settings, progress, ct).ConfigureAwait(false))
                    started.Add("OwnApi");
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex)
            {
                warnings.Add("OwnApi: " + ex.Message);
            }
        }

        var needsDocker = ids.Contains("searxng") || ids.Contains("docker-mcp");
        var dockerReady = false;
        if (needsDocker)
        {
            if (!_docker.IsInstalled())
            {
                warnings.Add("Docker is required by installed MCP but not installed");
            }
            else
            {
                try
                {
                    dockerReady = await _docker.StartDesktopAsync(ct).ConfigureAwait(false);
                    if (!dockerReady)
                        warnings.Add("Docker daemon did not start");
                    else if (ids.Contains("docker-mcp"))
                        started.Add("Docker");
                }
                catch (OperationCanceledException)
                {
                    throw;
                }
                catch (Exception ex)
                {
                    warnings.Add("Docker: " + ex.Message);
                }
            }
        }

        if (ids.Contains("searxng") && dockerReady)
        {
            try
            {
                var info = await _docker.InspectAsync(settings.ResolvedContainerName(), ct).ConfigureAwait(false);
                if (!info.Exists || !info.Running)
                    await _searxng.EnsureContainerAsync(settings, recreate: false, progress, ct).ConfigureAwait(false);
                started.Add("SearXNG");
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex)
            {
                warnings.Add("SearXNG: " + ex.Message);
            }
        }

        if (ids.Contains("kompas-3d"))
        {
            try
            {
                if (!File.Exists(McpCatalog.KompasExePath()) || !KompasConfig.Exists)
                    await _install.EnsureKompasMcpAsync(ct).ConfigureAwait(false);
                started.Add("KOMPAS MCP");
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex)
            {
                warnings.Add("KOMPAS: " + ex.Message);
            }
        }

        if (ids.Contains("mathcad") && !_install.IsMathcadMcpInstalled())
        {
            try
            {
                await _install.EnsureMathcadMcpAsync(ct).ConfigureAwait(false);
                started.Add("Mathcad MCP");
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex)
            {
                warnings.Add("Mathcad: " + ex.Message);
            }
        }

        if (ids.Contains("matlab") && !_install.IsMatlabMcpInstalled())
        {
            try
            {
                await _install.InstallMatlabMcpAsync(settings.MatlabInstallDir, ct).ConfigureAwait(false);
                started.Add("MATLAB MCP");
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex)
            {
                warnings.Add("MATLAB: " + ex.Message);
            }
        }

        if (ids.Contains("mermaid") && !_install.IsMermaidInstalled())
        {
            try
            {
                await _install.EnsureMermaidMcpAsync(ct).ConfigureAwait(false);
                started.Add("Mermaid MCP");
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex)
            {
                warnings.Add("Mermaid: " + ex.Message);
            }
        }

        var needsNode = ids.Any(id =>
        {
            var def = McpCatalog.All.FirstOrDefault(x => x.Id.Equals(id, StringComparison.OrdinalIgnoreCase));
            return def != null && McpCatalog.NeedsNpx(def);
        });
        if (needsNode && !_install.IsNodeInstalled())
        {
            try
            {
                await _install.InstallNodeAsync(ct).ConfigureAwait(false);
                started.Add("Node.js");
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex)
            {
                warnings.Add("Node.js: " + ex.Message);
            }
        }

        var needsOffice = ids.Any(id => id.StartsWith("office-", StringComparison.OrdinalIgnoreCase));
        if (needsOffice && !_install.IsPythonInstalled())
        {
            try
            {
                await _install.EnsureOfficeMcpAsync(ct).ConfigureAwait(false);
                started.Add("Python MCP");
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex)
            {
                warnings.Add("Python MCP: " + ex.Message);
            }
        }

        return new DependencyReport(started, warnings);
    }
}
