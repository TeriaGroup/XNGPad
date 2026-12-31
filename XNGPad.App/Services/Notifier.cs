using System.Drawing;
using System.Windows.Forms;

namespace XNGPad.App.Services;

public interface INotifier
{
    void Notify(string title, string message);
}

/// <summary>Windows tray balloon notifications for background events.</summary>
public sealed class TrayNotifier : INotifier, IDisposable
{
    private readonly NotifyIcon _icon;
    private bool _disposed;

    public TrayNotifier()
    {
        Icon? icon = null;
        try
        {
            var exe = Environment.ProcessPath;
            if (!string.IsNullOrEmpty(exe))
                icon = Icon.ExtractAssociatedIcon(exe);
        }
        catch
        {
            icon = null;
        }
        _icon = new NotifyIcon
        {
            Icon = icon ?? SystemIcons.Application,
            Visible = true,
            Text = "XNGPad"
        };
    }

    public void Notify(string title, string message)
    {
        if (_disposed || string.IsNullOrWhiteSpace(message))
            return;
        try
        {
            _icon.ShowBalloonTip(5000, title, message.Length > 250 ? message[..250] : message, ToolTipIcon.Info);
        }
        catch
        {
            // notifications must never break the app
        }
    }

    public void Dispose()
    {
        if (_disposed)
            return;
        _disposed = true;
        try
        {
            _icon.Visible = false;
            _icon.Dispose();
        }
        catch
        {
        }
    }
}
