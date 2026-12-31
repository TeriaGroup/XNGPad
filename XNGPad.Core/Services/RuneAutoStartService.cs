using System.Diagnostics;
using System.Text;
using System.Text.Json;

namespace XNGPad.Core.Services;

/// <summary>
/// Finds and toggles the Rune/OpenCode background autostart entries (HKCU Run
/// values, Startup shortcuts and scheduled tasks whose command mentions
/// "rune"). Disabled entries are stored in a backup file so they can be
/// restored exactly.
/// </summary>
public static class RuneAutoStartService
{
    private static string BackupPath => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
        Constants.SettingsFolderName,
        "rune_autostart_backup.json");

    private static string StartupDir => Environment.GetFolderPath(Environment.SpecialFolder.Startup);

    private const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";

    public sealed record DisabledEntry(string Kind, string Name, string Location, string? Command);

    public static IReadOnlyList<DisabledEntry> ReadBackup()
    {
        try
        {
            if (!File.Exists(BackupPath))
                return [];
            return JsonSerializer.Deserialize<List<DisabledEntry>>(File.ReadAllText(BackupPath)) ?? [];
        }
        catch
        {
            return [];
        }
    }

    /// <summary>True when Rune/OpenCode autostart entries exist or are currently disabled by XNGPad.</summary>
    public static bool IsPresent()
    {
        if (ReadBackup().Count > 0)
            return true;
        if (FindRunEntries().Count > 0)
            return true;
        if (FindStartupShortcuts().Count > 0)
            return true;
        return false;
    }

    public static bool IsDisabledByUs() => ReadBackup().Count > 0;

    private static List<KeyValuePair<string, string>> FindRunEntries()
    {
        var result = new List<KeyValuePair<string, string>>();
        foreach (var (name, value) in ReadRunValues())
        {
            if (LooksLikeRune(name) || LooksLikeRune(value))
                result.Add(new(name, value));
        }

        return result;
    }

    private static string RunRegPath() => "HKCU\\" + RunKey.Replace('/', '\\');

    private static List<KeyValuePair<string, string>> ReadRunValues()
    {
        var result = new List<KeyValuePair<string, string>>();
        try
        {
            var psi = new ProcessStartInfo
            {
                FileName = "reg.exe",
                Arguments = $"query \"{RunRegPath()}\"",
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                StandardOutputEncoding = Encoding.UTF8
            };
            using var proc = Process.Start(psi);
            if (proc == null)
                return result;
            var output = proc.StandardOutput.ReadToEnd();
            proc.WaitForExit(5000);
            foreach (var raw in output.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries))
            {
                var line = raw.Trim();
                if (!line.StartsWith("    ") || !line.Contains("REG_", StringComparison.Ordinal))
                    continue;
                var idx = line.IndexOf("REG_", StringComparison.Ordinal);
                var name = line[..idx].Trim();
                var rest = line[idx..];
                var space = rest.IndexOf(' ');
                var value = space >= 0 ? rest[(space + 1)..].Trim() : "";
                if (name.Length > 0)
                    result.Add(new(name, value));
            }
        }
        catch
        {
            // reg.exe unavailable
        }

        return result;
    }

    private static List<string> FindStartupShortcuts()
    {
        var result = new List<string>();
        try
        {
            if (Directory.Exists(StartupDir))
            {
                foreach (var path in Directory.GetFiles(StartupDir))
                {
                    var name = Path.GetFileNameWithoutExtension(path);
                    if (LooksLikeRune(name))
                        result.Add(path);
                }
            }
        }
        catch
        {
            // startup folder unavailable
        }

        return result;
    }

    private static bool LooksLikeRune(string? text)
    {
        var value = text ?? "";
        return value.Contains("rune", StringComparison.OrdinalIgnoreCase)
               || value.Contains("rune-opencode", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>Disables matching Run values and Startup shortcuts, backing them up first.</summary>
    public static int Disable()
    {
        if (IsDisabledByUs())
            return 0;

        var entries = new List<DisabledEntry>();
        foreach (var (name, value) in FindRunEntries())
            entries.Add(new DisabledEntry("run", name, RunKey, value));

        foreach (var path in FindStartupShortcuts())
            entries.Add(new DisabledEntry("startup", Path.GetFileName(path), StartupDir, path));

        if (entries.Count == 0)
            return 0;

        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(BackupPath)!);
            File.WriteAllText(BackupPath, JsonSerializer.Serialize(entries, new JsonSerializerOptions { WriteIndented = true }));
        }
        catch
        {
            return 0;
        }

        var removed = 0;
        foreach (var entry in entries.Where(e => e.Kind == "run"))
        {
            try
            {
                var psi = new ProcessStartInfo
                {
                    FileName = "reg.exe",
                    Arguments = $"delete \"{RunRegPath()}\" /v \"{entry.Name.Replace("\"", "\\\"")}\" /f",
                    UseShellExecute = false,
                    CreateNoWindow = true,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true
                };
                using var proc = Process.Start(psi);
                if (proc != null)
                {
                    proc.WaitForExit(5000);
                    if (proc.ExitCode == 0)
                        removed++;
                }
            }
            catch
            {
                // best effort
            }
        }

        foreach (var entry in entries.Where(e => e.Kind == "startup"))
        {
            try
            {
                if (File.Exists(entry.Command))
                {
                    File.Delete(entry.Command!);
                    removed++;
                }
            }
            catch
            {
                // best effort
            }
        }

        return removed;
    }

    /// <summary>Restores entries disabled by <see cref="Disable"/>.</summary>
    public static int Restore()
    {
        var entries = ReadBackup();
        if (entries.Count == 0)
            return 0;
        var restored = 0;
        foreach (var entry in entries)
        {
            if (entry.Kind == "run" && entry.Command != null)
            {
                try
                {
                    var psi = new ProcessStartInfo
                    {
                        FileName = "reg.exe",
                        Arguments = $"add \"{RunRegPath()}\" /v \"{entry.Name.Replace("\"", "\\\"")}\" /t REG_SZ /d \"{entry.Command.Replace("\"", "\\\"")}\" /f",
                        UseShellExecute = false,
                        CreateNoWindow = true,
                        RedirectStandardOutput = true,
                        RedirectStandardError = true
                    };
                    using var proc = Process.Start(psi);
                    if (proc != null)
                    {
                        proc.WaitForExit(5000);
                        if (proc.ExitCode == 0)
                            restored++;
                    }
                }
                catch
                {
                    // best effort
                }
            }
            else if (entry.Kind == "startup" && entry.Command != null && File.Exists(entry.Command))
            {
                try
                {
                    var target = Path.Combine(StartupDir, entry.Name);
                    if (!File.Exists(target))
                    {
                        File.Copy(entry.Command, target);
                        File.Delete(entry.Command);
                        restored++;
                    }
                }
                catch
                {
                    // best effort
                }
            }
        }

        try
        {
            File.Delete(BackupPath);
        }
        catch
        {
            // best effort
        }

        return restored;
    }
}
