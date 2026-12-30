using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;

namespace XNGPad.App;

// The window frame is drawn by the app itself (WindowChrome template in
// App.xaml), so only the DWM dark-mode flag and the thin window border are
// set here. The native caption colour is no longer touched: it used to paint
// a grey-black strip that did not match the app palette.
internal static class DarkCaption
{
    private const int UseImmersiveDarkMode = 20;
    private const int UseImmersiveDarkModeOld = 19;
    private const int BorderColor = 34;
    private const int WindowCornerPreference = 33;

    public static void Apply(Window window)
    {
        var hwnd = new WindowInteropHelper(window).EnsureHandle();
        var dark = 1;
        _ = DwmSetWindowAttribute(hwnd, UseImmersiveDarkMode, ref dark, sizeof(int));
        _ = DwmSetWindowAttribute(hwnd, UseImmersiveDarkModeOld, ref dark, sizeof(int));
        // COLORREF is 0x00BBGGRR: #273244 (BorderBrush) -> 0x00443227.
        var border = 0x00443227;
        _ = DwmSetWindowAttribute(hwnd, BorderColor, ref border, sizeof(int));
        var round = 2; // DWMWCP_ROUND
        _ = DwmSetWindowAttribute(hwnd, WindowCornerPreference, ref round, sizeof(int));
    }

    [DllImport("dwmapi.dll")]
    private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attr, ref int attrValue, int attrSize);
}
