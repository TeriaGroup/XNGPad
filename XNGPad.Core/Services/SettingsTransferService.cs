using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using XNGPad.Core.Models;

namespace XNGPad.Core.Services;

/// <summary>
/// Export/import of settings and named profiles. The whole payload is
/// encrypted with DPAPI for the current user, so secrets (proxy password,
/// tokens) are not readable on another machine or account.
/// </summary>
public static class SettingsTransferService
{
    public const string FilePrefix = "XNGPAD-DPAPI-1:";

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        PropertyNameCaseInsensitive = true
    };

    public static string ProfilesDir()
    {
        var dir = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
            Constants.SettingsFolderName,
            "profiles");
        Directory.CreateDirectory(dir);
        return dir;
    }

    public static string SanitizeName(string? name)
    {
        var text = (name ?? "").Trim();
        if (text.Length == 0)
            text = "default";
        foreach (var c in Path.GetInvalidFileNameChars())
            text = text.Replace(c, '_');
        text = Regex.Replace(text, @"\s+", " ");
        return text.Length > 60 ? text[..60] : text;
    }

    public static string Encrypt(string plain)
    {
        var bytes = Dpapi.Protect(Encoding.UTF8.GetBytes(plain));
        return FilePrefix + Convert.ToBase64String(bytes);
    }

    public static string Decrypt(string payload)
    {
        var text = (payload ?? "").Trim();
        if (!text.StartsWith(FilePrefix, StringComparison.Ordinal))
            throw new InvalidDataException("unsupported settings file");
        var bytes = Convert.FromBase64String(text[FilePrefix.Length..]);
        return Encoding.UTF8.GetString(Dpapi.Unprotect(bytes));
    }

    public static void Export(AppSettings settings, string path)
    {
        var json = JsonSerializer.Serialize(settings, JsonOptions);
        File.WriteAllText(path, Encrypt(json), new UTF8Encoding(false));
    }

    public static AppSettings Import(string path)
    {
        var text = File.ReadAllText(path, Encoding.UTF8);
        var json = Decrypt(text);
        return JsonSerializer.Deserialize<AppSettings>(json, JsonOptions)
            ?? throw new InvalidDataException("empty settings");
    }

    public static string SaveProfile(string name, AppSettings settings)
    {
        var path = Path.Combine(ProfilesDir(), SanitizeName(name) + ".xngpad");
        Export(settings, path);
        return path;
    }

    public static AppSettings? LoadProfile(string name)
    {
        var path = Path.Combine(ProfilesDir(), SanitizeName(name) + ".xngpad");
        if (!File.Exists(path))
            return null;
        return Import(path);
    }

    public static IReadOnlyList<string> ListProfiles()
    {
        try
        {
            return Directory.EnumerateFiles(ProfilesDir(), "*.xngpad")
                .Select(Path.GetFileNameWithoutExtension)
                .Where(x => !string.IsNullOrEmpty(x))
                .OrderBy(x => x, StringComparer.OrdinalIgnoreCase)
                .ToList()!;
        }
        catch
        {
            return [];
        }
    }
}
