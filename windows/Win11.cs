using System.Runtime.InteropServices;

namespace BlueHop;

/// <summary>Windows 11 window chrome: rounded corners and Mica / acrylic backdrops.</summary>
static class Win11
{
    public const int Mica = 2, Acrylic = 3;

    [DllImport("dwmapi.dll")] static extern int DwmSetWindowAttribute(IntPtr hwnd, int attr, ref int value, int size);

    public static void Style(IntPtr hwnd, int backdrop)
    {
        int round = 2; // DWMWCP_ROUND
        DwmSetWindowAttribute(hwnd, 33, ref round, 4);           // DWMWA_WINDOW_CORNER_PREFERENCE
        DwmSetWindowAttribute(hwnd, 38, ref backdrop, 4);        // DWMWA_SYSTEMBACKDROP_TYPE
        int dark = Theme.AppsDark ? 1 : 0;
        DwmSetWindowAttribute(hwnd, 20, ref dark, 4);            // DWMWA_USE_IMMERSIVE_DARK_MODE
    }
}

static class Theme
{
    static int Read(string name)
    {
        using var k = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize");
        return k?.GetValue(name) is int v ? v : 1;
    }
    public static bool AppsDark => Read("AppsUseLightTheme") == 0;
    public static bool TaskbarDark => Read("SystemUsesLightTheme") == 0;
}
