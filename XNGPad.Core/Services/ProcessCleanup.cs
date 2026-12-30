using System.Diagnostics;
using System.Text;

namespace XNGPad.Core.Services;

/// <summary>
/// Best-effort cleanup of processes XNGPad started (directly or through a
/// wrapper). Used on shutdown and by the "stop everything" action so nothing
/// keeps listening after the window is closed.
/// </summary>
public static class ProcessCleanup
{
    public static void KillTree(int pid)
    {
        if (pid <= 0)
            return;
        try
        {
            using var proc = Process.GetProcessById(pid);
            if (!proc.HasExited)
                proc.Kill(entireProcessTree: true);
        }
        catch
        {
            // already gone or access denied
        }
    }

    public static bool KillFromPidFile(string path)
    {
        try
        {
            if (!File.Exists(path))
                return false;
            var text = File.ReadAllText(path).Trim();
            if (!int.TryParse(text, out var pid))
                return false;
            return KillTreeAndWait(pid);
        }
        catch
        {
            return false;
        }
    }

    public static bool KillTreeAndWait(int pid, int waitMs = 4000)
    {
        if (pid <= 0)
            return false;
        try
        {
            using var proc = Process.GetProcessById(pid);
            if (proc.HasExited)
                return false;
            proc.Kill(entireProcessTree: true);
            proc.WaitForExit(waitMs);
            return true;
        }
        catch
        {
            return false;
        }
    }

    /// <summary>PIDs of processes listening on the given local TCP port.</summary>
    public static IReadOnlyList<int> FindListeners(int port)
    {
        var result = new HashSet<int>();
        if (port is <= 0 or > 65535)
            return [];
        try
        {
            var psi = new ProcessStartInfo
            {
                FileName = Path.Combine(Environment.SystemDirectory, "netstat.exe"),
                Arguments = "-ano -p tcp",
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                StandardOutputEncoding = Encoding.UTF8
            };
            using var proc = Process.Start(psi);
            if (proc == null)
                return [];
            var text = proc.StandardOutput.ReadToEnd();
            proc.WaitForExit(5000);
            foreach (var raw in text.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries))
            {
                var line = raw.Trim();
                if (!line.StartsWith("TCP", StringComparison.OrdinalIgnoreCase))
                    continue;
                var parts = line.Split(' ', StringSplitOptions.RemoveEmptyEntries);
                if (parts.Length < 4)
                    continue;
                if (!TryPort(parts[1], out var localPort) || localPort != port)
                    continue;
                if (!int.TryParse(parts[^1], out var pid) || pid <= 0)
                    continue;
                result.Add(pid);
            }
        }
        catch
        {
            // netstat unavailable: fall back to pid files
        }

        return [.. result];
    }

    private static bool TryPort(string endpoint, out int port)
    {
        port = 0;
        var idx = endpoint.LastIndexOf(':');
        if (idx < 0 || idx + 1 >= endpoint.Length)
            return false;
        return int.TryParse(endpoint[(idx + 1)..], out port);
    }

    /// <summary>Kill every process listening on the local port.</summary>
    public static int KillListeners(int port)
    {
        var killed = 0;
        foreach (var pid in FindListeners(port))
        {
            if (KillTreeAndWait(pid))
                killed++;
        }

        return killed;
    }

    /// <summary>
    /// Kill processes with the given image name whose executable path starts
    /// with <paramref name="dirPrefix"/>. Useful for orphaned browser drivers.
    /// </summary>
    public static int KillByModulePath(string dirPrefix, params string[] imageNames)
    {
        if (string.IsNullOrWhiteSpace(dirPrefix))
            return 0;
        var normalized = dirPrefix.TrimEnd('\\', '/') + Path.DirectorySeparatorChar;
        var killed = 0;
        foreach (var name in imageNames)
        {
            Process[] procs;
            try
            {
                procs = Process.GetProcessesByName(name);
            }
            catch
            {
                continue;
            }

            foreach (var proc in procs)
            {
                try
                {
                    var path = proc.MainModule?.FileName ?? "";
                    if (path.StartsWith(normalized, StringComparison.OrdinalIgnoreCase)
                        && KillTreeAndWait(proc.Id))
                    {
                        killed++;
                    }
                }
                catch
                {
                    // process exited or belongs to another user
                }
                finally
                {
                    proc.Dispose();
                }
            }
        }

        return killed;
    }
}
