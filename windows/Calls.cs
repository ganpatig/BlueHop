using Microsoft.Win32;

namespace BlueHop;

/// <summary>
/// "On a call" for Windows: some app is using the microphone right now (Teams, Zoom, WhatsApp, a browser meeting…).
/// Read from the same per-app record that drives the microphone-in-use icon: LastUsedTimeStop is 0 while it's in use.
/// </summary>
public static class Calls
{
    const string Root = @"Software\Microsoft\Windows\CurrentVersion\CapabilityAccessManager\ConsentStore\microphone";

    public static string? MicInUseBy()
    {
        try
        {
            using var root = Registry.CurrentUser.OpenSubKey(Root);
            if (root == null) return null;
            foreach (var name in root.GetSubKeyNames())
            {
                using var k = root.OpenSubKey(name);
                if (k == null) continue;
                if (name == "NonPackaged")
                {
                    foreach (var sub in k.GetSubKeyNames())
                    {
                        using var k2 = k.OpenSubKey(sub);
                        if (InUse(k2)) return sub;
                    }
                }
                else if (InUse(k)) return name;
            }
        }
        catch { }
        return null;
    }

    static bool InUse(RegistryKey? k) =>
        k?.GetValue("LastUsedTimeStart") is long start && start > 0 && k.GetValue("LastUsedTimeStop") is long stop && stop == 0;
}
