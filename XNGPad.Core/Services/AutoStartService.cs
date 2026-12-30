using XNGPad.Core.Models;

namespace XNGPad.Core.Services;

/// <summary>
/// Hidden logon autostart through Windows Task Scheduler. Tasks are created for
/// the current user only and run with a limited token when that user signs in.
/// XNGPad.exe is a GUI binary, so --task runs the job without a console window.
/// </summary>
public static class AutoStartService
{
    public const string DeepSeek = "deepseek";
    public const string Searxng = "searxng";
    public const string OpenCode = "opencode";

    public static readonly IReadOnlyList<string> AllTasks = [DeepSeek, Searxng, OpenCode];

    public static string TaskName(string task) => "XNGPad." + (NormalizeTask(task) ?? throw new ArgumentException("Unknown autostart task", nameof(task)));

    public static string CurrentUser()
    {
        var domain = Environment.UserDomainName;
        var user = Environment.UserName;
        return string.IsNullOrWhiteSpace(domain) ? user : domain + "\\" + user;
    }

    public static string? NormalizeTask(string? task)
    {
        var value = (task ?? "").Trim().ToLowerInvariant();
        return AllTasks.Contains(value) ? value : null;
    }

    public static bool IsAllowed(string? task) => NormalizeTask(task) != null;

    public static IReadOnlyList<string> BuildAddArgs(string task, string exePath, string? user = null)
    {
        var id = NormalizeTask(task) ?? throw new ArgumentException("Unknown autostart task", nameof(task));
        var command = $"\"{exePath.Trim()}\" --task {id}";
        return
        [
            "/create",
            "/tn", TaskName(id),
            "/tr", command,
            "/sc", "onlogon",
            "/ru", string.IsNullOrWhiteSpace(user) ? CurrentUser() : user,
            "/it",
            "/rl", "limited",
            "/f"
        ];
    }

    public static IReadOnlyList<string> BuildDeleteArgs(string task)
    {
        var id = NormalizeTask(task) ?? throw new ArgumentException("Unknown autostart task", nameof(task));
        return ["/delete", "/tn", TaskName(id), "/f"];
    }

    public static IReadOnlyList<string> BuildQueryArgs(string task)
    {
        var id = NormalizeTask(task) ?? throw new ArgumentException("Unknown autostart task", nameof(task));
        return ["/query", "/tn", TaskName(id)];
    }

    public static async Task<bool> IsEnabledAsync(
        IProcessRunner runner,
        string task,
        CancellationToken ct = default)
    {
        if (!IsAllowed(task))
            return false;
        var result = await runner.RunAsync(
            SchtasksExe(),
            BuildQueryArgs(task),
            TimeSpan.FromSeconds(15),
            ct).ConfigureAwait(false);
        return result.Success;
    }

    public static async Task SetEnabledAsync(
        IProcessRunner runner,
        string task,
        string exePath,
        bool enabled,
        CancellationToken ct = default)
    {
        var id = NormalizeTask(task) ?? throw new ArgumentException("Unknown autostart task", nameof(task));
        if (enabled)
        {
            var args = BuildAddArgs(id, exePath);
            var result = await runner.RunAsync(
                SchtasksExe(),
                args,
                TimeSpan.FromSeconds(20),
                ct).ConfigureAwait(false);
            if (!result.Success)
                throw new XNGPadException("ErrorAutoStart") { Detail = DockerError.ShortMessage(result.Combined) };
            return;
        }

        if (!await IsEnabledAsync(runner, id, ct).ConfigureAwait(false))
            return;
        var del = await runner.RunAsync(
            SchtasksExe(),
            BuildDeleteArgs(id),
            TimeSpan.FromSeconds(20),
            ct).ConfigureAwait(false);
        if (!del.Success)
            throw new XNGPadException("ErrorAutoStart") { Detail = DockerError.ShortMessage(del.Combined) };
    }

    private static string SchtasksExe() => Path.Combine(Environment.SystemDirectory, "schtasks.exe");
}
