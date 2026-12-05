using System.Runtime.InteropServices;

namespace BlueHop;

/// <summary>
/// Classic Bluetooth service switch (bthprops): turning a paired device's audio service off drops its link, turning
/// it back on makes Windows connect again. Works under drivers that ignore the KS one-shot (e.g. Intel audio offload).
/// </summary>
public static class BtService
{
    public static readonly Guid A2dpSink = new("0000110B-0000-1000-8000-00805F9B34FB");
    public static readonly Guid Handsfree = new("0000111E-0000-1000-8000-00805F9B34FB");
    public static readonly Guid Headset = new("00001108-0000-1000-8000-00805F9B34FB");

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    struct DEVICE_INFO
    {
        public int dwSize; public ulong Address; public uint ulClassofDevice;
        public int fConnected, fRemembered, fAuthenticated;
        public SYSTEMTIME stLastSeen, stLastUsed;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 248)] public string szName;
    }
    [StructLayout(LayoutKind.Sequential)] struct SYSTEMTIME { public short a, b, c, d, e, f, g, h; }
    [StructLayout(LayoutKind.Sequential)] struct FIND_RADIO_PARAMS { public int dwSize; }

    [DllImport("bthprops.cpl")] static extern IntPtr BluetoothFindFirstRadio(ref FIND_RADIO_PARAMS p, out IntPtr radio);
    [DllImport("bthprops.cpl")] static extern bool BluetoothFindRadioClose(IntPtr find);
    [DllImport("bthprops.cpl")] static extern int BluetoothGetDeviceInfo(IntPtr radio, ref DEVICE_INFO info);
    [DllImport("bthprops.cpl")] static extern int BluetoothSetServiceState(IntPtr radio, ref DEVICE_INFO info, ref Guid service, int flags);
    [DllImport("bthprops.cpl")] static extern int BluetoothEnumerateInstalledServices(IntPtr radio, ref DEVICE_INFO info, ref int count, [Out] Guid[]? guids);
    [DllImport("kernel32.dll")] static extern bool CloseHandle(IntPtr h);

    static T WithDevice<T>(string mac, Func<IntPtr, DEVICE_INFO, T> f, T fail)
    {
        var fp = new FIND_RADIO_PARAMS { dwSize = Marshal.SizeOf<FIND_RADIO_PARAMS>() };
        var find = BluetoothFindFirstRadio(ref fp, out var radio);
        if (find == IntPtr.Zero) return fail;
        BluetoothFindRadioClose(find);
        try
        {
            var info = new DEVICE_INFO { dwSize = Marshal.SizeOf<DEVICE_INFO>(), Address = Convert.ToUInt64(mac, 16) };
            return BluetoothGetDeviceInfo(radio, ref info) == 0 ? f(radio, info) : fail;
        }
        finally { CloseHandle(radio); }
    }

    /// <summary>The paired device's name, from Windows' Bluetooth record.</summary>
    public static string? Name(string mac) => WithDevice<string?>(mac, (_, info) => string.IsNullOrWhiteSpace(info.szName) ? null : info.szName, null);

    /// <summary>The services Windows has switched on for the device.</summary>
    public static Guid[] Installed(string mac) => WithDevice(mac, (radio, info) =>
    {
        int n = 32;
        var g = new Guid[n];
        return BluetoothEnumerateInstalledServices(radio, ref info, ref n, g) == 0 ? g[..n] : [];
    }, []);

    /// <summary>Win32 error per service (0 = ok). Services the device doesn't have report an error and are harmless.</summary>
    public static List<(Guid svc, int err)> Set(string mac, bool on, params Guid[] services)
    {
        var res = new List<(Guid, int)>();
        var fp = new FIND_RADIO_PARAMS { dwSize = Marshal.SizeOf<FIND_RADIO_PARAMS>() };
        var find = BluetoothFindFirstRadio(ref fp, out var radio);
        if (find == IntPtr.Zero) { res.Add((Guid.Empty, Marshal.GetLastWin32Error())); return res; }
        BluetoothFindRadioClose(find);
        try
        {
            var info = new DEVICE_INFO { dwSize = Marshal.SizeOf<DEVICE_INFO>(), Address = Convert.ToUInt64(mac, 16) };
            int e = BluetoothGetDeviceInfo(radio, ref info);
            if (e != 0) { res.Add((Guid.Empty, e)); return res; }
            foreach (var g in services)
            {
                var s = g;
                res.Add((g, BluetoothSetServiceState(radio, ref info, ref s, on ? 1 : 0)));
            }
        }
        finally { CloseHandle(radio); }
        return res;
    }
}
