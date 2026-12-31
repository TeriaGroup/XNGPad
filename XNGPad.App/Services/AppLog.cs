using System.IO;
using XNGPad.Core.Services;

namespace XNGPad.App.Services;

public static class AppLog
{
    private static readonly object Gate = new();
    private static readonly Queue<string> Lines = new();

    public static string LogPath => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
        "XNGPad",
        "logs",
        "app.log");

    public static void Write(string line)
    {
        if (string.IsNullOrWhiteSpace(line))
            return;
        var safe = LogRedaction.Redact(line);
        var text = DateTime.Now.ToString("HH:mm:ss") + "  " + safe.Replace('\r', ' ').Replace('\n', ' ');
        lock (Gate)
        {
            Lines.Enqueue(text);
            while (Lines.Count > 500)
                Lines.Dequeue();
        }

        EgressService.AppendLog(LogPath, DateTime.Now.ToString("yyyy-MM-dd ") + text);
    }

    public static string Text()
    {
        lock (Gate)
            return Lines.Count == 0 ? "" : string.Join(Environment.NewLine, Lines);
    }
}
