using System.Security.Cryptography;
using System.Text.Json;

namespace BlueHop;

public sealed class Settings
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N")[..12];
    public string Name { get; set; } = Environment.MachineName;
    public string Code { get; set; } = NewCode();
    public string? HeadsetMac { get; set; }
    public bool Auto { get; set; } = true;
    public bool FirewallAsked { get; set; }
    /// <summary>Talk to nearby devices directly over Bluetooth LE when there's no shared network.</summary>
    public bool UseWifi { get; set; } = true;
    public bool UseBluetooth { get; set; } = true;
    /// <summary>Talk through the encrypted internet relay when devices are on different networks.</summary>
    public bool UseInternet { get; set; } = true;
    public string RelayServer { get; set; } = "https://ntfy.sh";
    /// <summary>Devices met before (id -> name, platform), so their Bluetooth beacons are recognised right away.</summary>
    public Dictionary<string, KnownPeer> KnownPeers { get; set; } = new();

    static string FilePath => Path.Combine(Log.Dir, "settings.json");

    /// <summary>8 characters from an alphabet without look-alikes (0/O, 1/I), shown as XXXX-XXXX.</summary>
    public static string NewCode()
    {
        const string abc = "ABCDEFGHJKLMNPQRSTUVWXYZ23456789";
        var c = new char[8];
        for (int i = 0; i < 8; i++) c[i] = abc[RandomNumberGenerator.GetInt32(abc.Length)];
        return new string(c, 0, 4) + "-" + new string(c, 4, 4);
    }

    public static Settings Load()
    {
        try { if (File.Exists(FilePath)) return JsonSerializer.Deserialize<Settings>(File.ReadAllText(FilePath)) ?? new(); }
        catch (Exception e) { Log.Write("settings: " + e.Message); }
        var s = new Settings();
        s.Save();
        return s;
    }

    public void Save()
    {
        Directory.CreateDirectory(Log.Dir);
        File.WriteAllText(FilePath, JsonSerializer.Serialize(this, new JsonSerializerOptions { WriteIndented = true }));
    }
}

public sealed class KnownPeer
{
    public string Name { get; set; } = "";
    public string Plat { get; set; } = "";
}
