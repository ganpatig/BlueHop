using System.Runtime.InteropServices;
using System.Text.RegularExpressions;

namespace BlueHop;

/// <summary>A paired Bluetooth audio device as Windows sees it.</summary>
public sealed record Headset(string Mac, string Name, bool Connected, IReadOnlyList<string> FilterIds);

/// <summary>
/// Connects and disconnects paired Bluetooth audio devices the same way the "Connect" / "Disconnect"
/// buttons in Windows Settings do: a one-shot KS property on the device's Bluetooth audio filter.
/// </summary>
public static class BtAudio
{
    static readonly Guid KSPROPSETID_BtAudio = new("7FA06C40-B8F6-4C7E-8556-E8C33A12E54D");
    const uint KSPROPERTY_ONESHOT_RECONNECT = 0, KSPROPERTY_ONESHOT_DISCONNECT = 1, KSPROPERTY_TYPE_GET = 1;
    static readonly Regex MacInId = new(@"&([0-9a-f]{12})_c", RegexOptions.IgnoreCase | RegexOptions.Compiled);

    /// <summary>
    /// Paired Bluetooth audio devices. A device can have endpoints on two drivers: Windows' Bluetooth audio driver
    /// (bthenum, whose id carries the MAC address) and, on PCs with Bluetooth audio offload (recent Intel chips),
    /// Intel's offload driver, which is the one in use while the device is connected. Both are grouped by the
    /// device's container id; the device counts as connected if any of its endpoints is active, and the one-shot
    /// connect/disconnect goes to every filter (both drivers support it).
    /// </summary>
    public static List<Headset> List()
    {
        var groups = new Dictionary<Guid, (string? mac, string? name, bool connected, List<string> filters)>();
        var en = (IMMDeviceEnumerator)new MMDeviceEnumeratorCom();
        foreach (var flow in new[] { 0 /*render*/, 1 /*capture*/ })
        {
            // All states: the bthenum endpoint is "not present" while the offload endpoint carries the audio.
            en.EnumAudioEndpoints(flow, 0xF, out var col);
            col.GetCount(out var n);
            for (uint i = 0; i < n; i++)
            {
                col.Item(i, out var dev);
                try
                {
                    string? filter;
                    try { filter = FilterIdOf(dev); } catch { continue; }
                    if (string.IsNullOrEmpty(filter)) continue;
                    dev.GetState(out var state);
                    dev.OpenPropertyStore(0, out var props);
                    if (Props.GetGuid(props, Props.ContainerId) is not { } container) continue;
                    if (!groups.TryGetValue(container, out var g)) g = (null, null, false, new List<string>());
                    var lower = filter.ToLowerInvariant();
                    if (lower.Contains("bthenum") || lower.Contains("bthhfenum"))
                    {
                        var m = MacInId.Match(filter);
                        if (m.Success) g.mac ??= m.Groups[1].Value.ToUpperInvariant();
                    }
                    g.name ??= Props.GetString(props, Props.InterfaceFriendlyName);
                    g.connected |= state == DEVICE_STATE_ACTIVE;
                    if (!g.filters.Contains(filter)) g.filters.Add(filter);
                    groups[container] = g;
                }
                catch (Exception e) { LogOnce("list: " + e.Message); }
                finally { Marshal.ReleaseComObject(dev); }
            }
        }
        // Only containers with a Bluetooth (bthenum) endpoint are Bluetooth devices; built-in speakers etc. drop out here.
        var list = groups.Values.Where(g => g.mac != null)
            .Select(g => new Headset(g.mac!, g.name ?? "Bluetooth audio", g.connected, g.filters)).ToList();
        // Headphones we handed to another device by switching their audio service off have no audio endpoints until
        // it's switched back on, so Windows doesn't list them. Keep them, or we could never take them back.
        foreach (var mac in OffMacs())
            if (!list.Any(h => h.Mac == mac))
                list.Add(new Headset(mac, NameOf(mac), false, []));
        return list;
    }

    /// <summary>Diagnostics: every audio endpoint with its state and the KS filter it's wired to.</summary>
    public static IEnumerable<string> DescribeEndpoints()
    {
        var en = (IMMDeviceEnumerator)new MMDeviceEnumeratorCom();
        var lines = new List<string>();
        foreach (var flow in new[] { 0, 1 })
        {
            en.EnumAudioEndpoints(flow, 0xF, out var col);
            col.GetCount(out var n);
            for (uint i = 0; i < n; i++)
            {
                col.Item(i, out var dev);
                try
                {
                    dev.GetState(out var state);
                    dev.OpenPropertyStore(0, out var props);
                    string? filter = null;
                    try { filter = FilterIdOf(dev); } catch (Exception e) { filter = "ERR " + e.Message; }
                    var ks = filter != null && filter.StartsWith("{") ? KsSupport(filter) : "";
                    lines.Add($"{(flow == 0 ? "out" : "in ")} state={state} name={Props.GetString(props, Props.InterfaceFriendlyName)} container={Props.GetGuid(props, Props.ContainerId)} ks={ks} filter={filter}");
                }
                catch (Exception e) { lines.Add("ERR " + e.Message); }
                finally { Marshal.ReleaseComObject(dev); }
            }
        }
        return lines;
    }

    /// <summary>Asks the filter (without doing anything) whether it supports the Bluetooth one-shot properties.</summary>
    static string KsSupport(string filterId)
    {
        try
        {
            var en = (IMMDeviceEnumerator)new MMDeviceEnumeratorCom();
            en.GetDevice(filterId, out var dev);
            var iid = typeof(IKsControl).GUID;
            dev.Activate(ref iid, CLSCTX_ALL, IntPtr.Zero, out var o);
            var ks = (IKsControl)o;
            var res = new List<string>();
            foreach (var id in new[] { KSPROPERTY_ONESHOT_RECONNECT, KSPROPERTY_ONESHOT_DISCONNECT })
            {
                var p = new KSPROPERTY { Set = KSPROPSETID_BtAudio, Id = id, Flags = 0x200 /*KSPROPERTY_TYPE_BASICSUPPORT*/ };
                uint flags = 0;
                unsafe { int hr = ks.KsProperty(ref p, (uint)Marshal.SizeOf<KSPROPERTY>(), (IntPtr)(&flags), 4, out _); res.Add($"{id}:0x{hr:X8}/{flags}"); }
            }
            return string.Join(",", res);
        }
        catch (Exception e) { return "n/a " + e.Message; }
    }

    public static bool Connect(Headset h) => SendAll(h, KSPROPERTY_ONESHOT_RECONNECT);
    public static bool Disconnect(Headset h) => SendAll(h, KSPROPERTY_ONESHOT_DISCONNECT);

    static readonly Guid[] AudioServices = [BtService.A2dpSink, BtService.Handsfree, BtService.Headset];

    static async Task<bool> WaitFor(string mac, bool connected, int ms)
    {
        for (int t = 0; t < ms; t += 250)
        {
            await Task.Delay(250);
            if ((List().FirstOrDefault(x => x.Mac == mac)?.Connected ?? false) == connected) return true;
        }
        return false;
    }

    // Which audio services we switched off, per device, kept on disk so a restart still turns them back on.
    static readonly string OffFile = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "BlueHop", "services-off.txt");

    static Dictionary<string, Guid[]> LoadOff()
    {
        try
        {
            return File.ReadAllLines(OffFile).Select(l => l.Split(' ', StringSplitOptions.RemoveEmptyEntries)).Where(p => p.Length > 1)
                .ToDictionary(p => p[0], p => p[1..].Select(Guid.Parse).ToArray());
        }
        catch { return new(); }
    }

    static void SaveOff(Dictionary<string, Guid[]> d)
    {
        offCache = (DateTime.MinValue, []);
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(OffFile)!);
            File.WriteAllLines(OffFile, d.Select(kv => kv.Key + " " + string.Join(" ", kv.Value)));
        }
        catch (Exception e) { Log.Write("services-off: " + e.Message); }
    }

    static readonly SemaphoreSlim svcGate = new(1, 1);

    // One switch at a time: a connect right after a disconnect must wait for the (slow) switch-off to finish.
    static void LogSet(string mac, bool on, Guid[] svcs)
    {
        svcGate.Wait();
        try { LogSetCore(mac, on, svcs); } finally { svcGate.Release(); }
    }

    static void LogSetCore(string mac, bool on, Guid[] svcs)
    {
        var sw = System.Diagnostics.Stopwatch.StartNew();
        var r = BtService.Set(mac, on, svcs);
        Log.Write($"service {(on ? "on" : "off")} {mac}: {string.Join(", ", r.Select(x => $"{x.svc.ToString()[4..8]}={x.err}"))} ({sw.ElapsedMilliseconds} ms)");
    }

    /// <summary>Off: only the audio services the device actually has (asking for missing ones stalls for seconds).</summary>
    static Task ServicesOff(string mac) => Task.Run(() =>
    {
        var have = BtService.Installed(mac);
        var svcs = AudioServices.Where(have.Contains).ToArray();
        if (svcs.Length == 0) svcs = [BtService.A2dpSink];
        lock (AudioServices)
        {
            var d = LoadOff();
            d[mac] = d.TryGetValue(mac, out var old) ? old.Union(svcs).ToArray() : svcs;
            SaveOff(d);
        }
        LogSet(mac, false, svcs);
    });

    /// <summary>On: what we switched off before, else just A2DP.</summary>
    static Task ServicesOn(string mac) => Task.Run(() =>
    {
        Guid[] svcs;
        lock (AudioServices)
        {
            var d = LoadOff();
            svcs = d.TryGetValue(mac, out var s) ? s : [BtService.A2dpSink];
            if (d.Remove(mac)) SaveOff(d);
        }
        // A2DP first: it's the one that carries music and the one Windows connects on.
        LogSet(mac, true, svcs.OrderBy(g => g != BtService.A2dpSink).ToArray());
    });

    static readonly Dictionary<string, string> names = new();
    static string NameOf(string mac)
    {
        lock (names)
        {
            if (!names.TryGetValue(mac, out var n)) names[mac] = n = BtService.Name(mac) ?? "Bluetooth audio";
            return n;
        }
    }

    static (DateTime at, string[] macs) offCache = (DateTime.MinValue, []);
    static string[] OffMacs()
    {
        lock (AudioServices)
        {
            if (DateTime.UtcNow - offCache.at > TimeSpan.FromSeconds(2)) offCache = (DateTime.UtcNow, LoadOff().Keys.ToArray());
            return offCache.macs;
        }
    }

    static readonly Dictionary<string, DateTime> logged = new();
    /// <summary>The same message at most once a minute (List runs every second).</summary>
    static void LogOnce(string msg)
    {
        lock (logged)
        {
            if (logged.TryGetValue(msg, out var t) && DateTime.UtcNow - t < TimeSpan.FromMinutes(1)) return;
            logged[msg] = DateTime.UtcNow;
        }
        Log.Write(msg);
    }

    static bool WeSwitchedOff(string mac) { lock (AudioServices) return LoadOff().ContainsKey(mac); }

    /// <summary>
    /// Connect the headphones. First the audio driver's own reconnect; if the driver ignores it (Intel audio offload
    /// does) or the service was switched off by <see cref="DisconnectAsync"/>, switch the audio services on, which makes
    /// Windows connect. <paramref name="deep"/> also cycles the services off and on, for a stubborn link.
    /// </summary>
    public static async Task<bool> ConnectAsync(string mac, bool deep)
    {
        var h = List().FirstOrDefault(x => x.Mac == mac);
        if (h == null) return false;
        if (h.Connected) return true;
        if (!WeSwitchedOff(mac))
        {
            Connect(h);
            if (await WaitFor(mac, true, 3000)) return true;
        }
        await ServicesOn(mac);
        if (await WaitFor(mac, true, 6000)) return true;
        if (!deep) return false;
        await ServicesOff(mac);
        await ServicesOn(mac);
        return await WaitFor(mac, true, 6000);
    }

    /// <summary>Disconnect: the driver's own disconnect, else switch the audio services off (they come back on with the next connect).</summary>
    public static async Task<bool> DisconnectAsync(string mac)
    {
        var h = List().FirstOrDefault(x => x.Mac == mac);
        if (h == null || !h.Connected) return true;
        Disconnect(h);
        if (await WaitFor(mac, false, 2000)) return true;
        // Switching a service off blocks for up to ~20 s while Windows unloads the driver, but the link usually
        // drops in a few seconds: don't wait for the call, watch the link.
        var off = ServicesOff(mac);
        var done = await Task.WhenAny(off.ContinueWith(_ => WaitFor(mac, false, 3000)).Unwrap(), WaitFor(mac, false, 25000));
        return await done;
    }

    /// <summary>Test helper: one KS one-shot with explicit flags to every filter of a device.</summary>
    public static void Raw(Headset h, uint prop, uint flags)
    {
        var en = (IMMDeviceEnumerator)new MMDeviceEnumeratorCom();
        foreach (var id in h.FilterIds)
        {
            try
            {
                en.GetDevice(id, out var dev);
                var iid = typeof(IKsControl).GUID;
                dev.Activate(ref iid, CLSCTX_ALL, IntPtr.Zero, out var o);
                var p = new KSPROPERTY { Set = KSPROPSETID_BtAudio, Id = prop, Flags = flags };
                int hr = ((IKsControl)o).KsProperty(ref p, (uint)Marshal.SizeOf<KSPROPERTY>(), IntPtr.Zero, 0, out _);
                Console.WriteLine($"hr=0x{hr:X8} {id[..Math.Min(70, id.Length)]}");
            }
            catch (Exception e) { Console.WriteLine($"{e.Message} {id[..Math.Min(70, id.Length)]}"); }
        }
    }

    static bool SendAll(Headset h, uint prop)
    {
        var en = (IMMDeviceEnumerator)new MMDeviceEnumeratorCom();
        bool any = false;
        // A2DP filters first: reconnecting A2DP usually brings the hands-free profile along.
        foreach (var id in h.FilterIds.OrderBy(f => f.Contains("bthhfenum", StringComparison.OrdinalIgnoreCase)))
        {
            try
            {
                en.GetDevice(id, out var dev);
                var iid = typeof(IKsControl).GUID;
                dev.Activate(ref iid, CLSCTX_ALL, IntPtr.Zero, out var o);
                var ks = (IKsControl)o;
                var p = new KSPROPERTY { Set = KSPROPSETID_BtAudio, Id = prop, Flags = KSPROPERTY_TYPE_GET };
                int hr = ks.KsProperty(ref p, (uint)Marshal.SizeOf<KSPROPERTY>(), IntPtr.Zero, 0, out _);
                Log.Write($"ks {(prop == 0 ? "connect" : "disconnect")} {h.Name} hr=0x{hr:X8}");
                any |= hr >= 0;
                Marshal.ReleaseComObject(ks);
                Marshal.ReleaseComObject(dev);
            }
            catch (Exception e) { Log.Write($"ks {id}: {e.Message}"); }
        }
        return any;
    }

    /// <summary>The KS filter device id an audio endpoint is wired to.</summary>
    static string? FilterIdOf(IMMDevice dev)
    {
        var iid = typeof(IDeviceTopology).GUID;
        dev.Activate(ref iid, CLSCTX_ALL, IntPtr.Zero, out var o);
        var topo = (IDeviceTopology)o;
        try
        {
            topo.GetConnector(0, out var conn);
            conn.GetDeviceIdConnectedTo(out var id);
            Marshal.ReleaseComObject(conn);
            return id;
        }
        catch { return null; }
        finally { Marshal.ReleaseComObject(topo); }
    }

    /// <summary>Loudest sample level (0..1) currently going to the default speakers/headphones.</summary>
    public static float DefaultOutputPeak()
    {
        try
        {
            var en = (IMMDeviceEnumerator)new MMDeviceEnumeratorCom();
            en.GetDefaultAudioEndpoint(0, 1 /*eMultimedia*/, out var dev);
            var iid = typeof(IAudioMeterInformation).GUID;
            dev.Activate(ref iid, CLSCTX_ALL, IntPtr.Zero, out var o);
            var meter = (IAudioMeterInformation)o;
            meter.GetPeakValue(out var peak);
            Marshal.ReleaseComObject(meter);
            Marshal.ReleaseComObject(dev);
            return peak;
        }
        catch { return 0; }
    }

    const uint DEVICE_STATE_ACTIVE = 1, DEVICE_STATE_UNPLUGGED = 8, CLSCTX_ALL = 23;

    [StructLayout(LayoutKind.Sequential)]
    struct KSPROPERTY { public Guid Set; public uint Id; public uint Flags; }

    [ComImport, Guid("BCDE0395-E52F-467C-8E3D-C4579291692E")] class MMDeviceEnumeratorCom { }

    [ComImport, Guid("A95664D2-9614-4F35-A746-DE8DB63617E6"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IMMDeviceEnumerator
    {
        void EnumAudioEndpoints(int dataFlow, uint stateMask, out IMMDeviceCollection devices);
        void GetDefaultAudioEndpoint(int dataFlow, int role, out IMMDevice device);
        void GetDevice([MarshalAs(UnmanagedType.LPWStr)] string id, out IMMDevice device);
    }

    [ComImport, Guid("0BD7A1BE-7A1A-44DB-8397-CC5392387B5E"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IMMDeviceCollection
    {
        void GetCount(out uint count);
        void Item(uint index, out IMMDevice device);
    }

    [ComImport, Guid("D666063F-1587-4E43-81F1-B948E807363F"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IMMDevice
    {
        void Activate(ref Guid iid, uint clsCtx, IntPtr activationParams, [MarshalAs(UnmanagedType.IUnknown)] out object iface);
        void OpenPropertyStore(uint access, out Props.IPropertyStore store);
        void GetId([MarshalAs(UnmanagedType.LPWStr)] out string id);
        void GetState(out uint state);
    }

    [ComImport, Guid("2A07407E-6497-4A18-9787-32F79BD0D98F"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IDeviceTopology
    {
        void GetConnectorCount(out uint count);
        void GetConnector(uint index, out IConnector connector);
    }

    [ComImport, Guid("9C2C4058-23F5-41DE-877A-DF3AF236A09E"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IConnector
    {
        void GetType(out int type);
        void GetDataFlow(out int flow);
        void ConnectTo(IConnector other);
        void Disconnect();
        void IsConnected([MarshalAs(UnmanagedType.Bool)] out bool connected);
        void GetConnectedTo(out IConnector other);
        void GetConnectorIdConnectedTo([MarshalAs(UnmanagedType.LPWStr)] out string id);
        void GetDeviceIdConnectedTo([MarshalAs(UnmanagedType.LPWStr)] out string id);
    }

    [ComImport, Guid("28F54685-06FD-11D2-B27A-00A0C9223196"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IKsControl
    {
        [PreserveSig] int KsProperty(ref KSPROPERTY property, uint propertyLength, IntPtr data, uint dataLength, out uint returned);
    }

    [ComImport, Guid("C02216F6-8C67-4B5B-9D00-D008E73E0064"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IAudioMeterInformation
    {
        void GetPeakValue(out float peak);
    }
}

static class Props
{
    [StructLayout(LayoutKind.Sequential)]
    public struct PROPERTYKEY { public Guid fmtid; public uint pid; }

    [StructLayout(LayoutKind.Sequential)]
    public struct PROPVARIANT { public ushort vt; ushort r1, r2, r3; public IntPtr p; public IntPtr p2; }

    public static readonly PROPERTYKEY ContainerId = new() { fmtid = new("8C7ED206-3F8A-4827-B3AB-AE9E1FAEFC6C"), pid = 2 };
    public static readonly PROPERTYKEY InterfaceFriendlyName = new() { fmtid = new("026E516E-B814-414B-83CD-856D6FEF4822"), pid = 2 };

    [ComImport, Guid("886D8EEB-8CF2-4446-8D02-CDBA1DBDCF99"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    public interface IPropertyStore
    {
        void GetCount(out uint count);
        void GetAt(uint index, out PROPERTYKEY key);
        void GetValue(ref PROPERTYKEY key, out PROPVARIANT value);
    }

    [DllImport("ole32.dll")] static extern int PropVariantClear(ref PROPVARIANT pv);

    public static string? GetString(IPropertyStore s, PROPERTYKEY k)
    {
        s.GetValue(ref k, out var v);
        try { return v.vt == 31 ? Marshal.PtrToStringUni(v.p) : null; }
        finally { PropVariantClear(ref v); }
    }

    public static Guid? GetGuid(IPropertyStore s, PROPERTYKEY k)
    {
        s.GetValue(ref k, out var v);
        try { return v.vt == 72 ? Marshal.PtrToStructure<Guid>(v.p) : null; }
        finally { PropVariantClear(ref v); }
    }
}
