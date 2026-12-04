using Microsoft.Win32;

namespace BlueHop;

public static class AutoStart
{
    const string Key = @"Software\Microsoft\Windows\CurrentVersion\Run";

    public static bool Enabled
    {
        get { using var k = Registry.CurrentUser.OpenSubKey(Key); return k?.GetValue("BlueHop") != null; }
        set
        {
            using var k = Registry.CurrentUser.CreateSubKey(Key);
            if (value) k.SetValue("BlueHop", $"\"{Environment.ProcessPath}\" --tray");
            else k.DeleteValue("BlueHop", false);
        }
    }
}
