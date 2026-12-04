using System.Collections.Concurrent;
using System.Runtime.InteropServices.WindowsRuntime;
using System.Security.Cryptography;
using System.Text;
using Windows.Devices.Bluetooth;
using Windows.Devices.Bluetooth.Advertisement;
using Windows.Devices.Bluetooth.GenericAttributeProfile;

namespace BlueHop;

/// <summary>
/// Bluetooth LE path between your own devices, for when they share no network (the way Apple devices hand off AirPods).
/// Each device advertises the BlueHop service with 8 bytes of service data:
///   group tag = HMAC-SHA256(pair key, "bluehop-ble")[0..4]  (only devices with your pair code recognise it)
///   device    = SHA-256(device id)[0..4]
/// and runs a GATT server with one writable characteristic. Messages are written to the other device's
/// characteristic in chunks of [msgId u16 LE][index][count] + up to 180 bytes.
/// </summary>
public sealed class Ble : IDisposable
{
    public static readonly Guid ServiceUuid = new("6b1e0f2a-8d4c-4b6e-9a51-3f2c7d9e4b10");
    public static readonly Guid MessageUuid = new("6b1e0f2b-8d4c-4b6e-9a51-3f2c7d9e4b10");
    const int ChunkData = 180;

    readonly string selfId;
    readonly byte[] selfHash;
    readonly Action<string> deliver;
    byte[] tag = new byte[4];
    bool enabled;
    GattServiceProvider? provider;
    BluetoothLEAdvertisementWatcher? watcher;
    readonly ConcurrentDictionary<string, (ulong addr, DateTime seen)> nearby = new();
    readonly ConcurrentDictionary<ulong, GattCharacteristic> links = new();
    readonly ConcurrentDictionary<ulong, SemaphoreSlim> locks = new();
    readonly ConcurrentDictionary<string, byte[]?[]> partial = new();
    int msgId;
    readonly SemaphoreSlim startGate = new(1, 1);

    public string State { get; private set; } = "Off";
    public event Action? StateChanged;

    public Ble(string selfId, Action<string> deliver)
    {
        this.selfId = selfId;
        this.deliver = deliver;
        selfHash = HashOf(selfId);
    }

    public static byte[] HashOf(string id) => SHA256.HashData(Encoding.UTF8.GetBytes(id))[..4];
    public static byte[] TagFor(string code) => HMACSHA256.HashData(Net.KeyFor(code), Encoding.UTF8.GetBytes("bluehop-ble"))[..4];

    void SetState(string st) { if (st != State) { State = st; Log.Write("bluetooth link: " + st); StateChanged?.Invoke(); } }

    public void Configure(bool on, string code)
    {
        enabled = on;
        tag = TagFor(code);
        nearby.Clear();
        _ = Restart();
    }

    async Task Restart()
    {
        await startGate.WaitAsync();
        try
        {
            Stop();
            if (!enabled) { SetState("Off"); return; }
            var adapter = await BluetoothAdapter.GetDefaultAsync();
            if (adapter == null || !adapter.IsLowEnergySupported) { SetState("Not supported"); return; }

            watcher = new BluetoothLEAdvertisementWatcher { ScanningMode = BluetoothLEScanningMode.Active };
            watcher.Received += OnAdvertisement;
            watcher.Start();

            if (!adapter.IsPeripheralRoleSupported) { SetState("Send only"); return; }
            var res = await GattServiceProvider.CreateAsync(ServiceUuid);
            if (res.Error != BluetoothError.Success) { SetState("Send only"); Log.Write($"gatt: {res.Error}"); return; }
            provider = res.ServiceProvider;
            var ch = await provider.Service.CreateCharacteristicAsync(MessageUuid, new GattLocalCharacteristicParameters
            {
                CharacteristicProperties = GattCharacteristicProperties.Write | GattCharacteristicProperties.WriteWithoutResponse,
                WriteProtectionLevel = GattProtectionLevel.Plain,
            });
            ch.Characteristic.WriteRequested += OnWrite;
            byte[] serviceData = [.. tag, .. selfHash];
            provider.StartAdvertising(new GattServiceProviderAdvertisingParameters
            {
                IsConnectable = true,
                IsDiscoverable = true,
                ServiceData = serviceData.AsBuffer(),
            });
            SetState("On");
        }
        catch (Exception e) { Log.Write("ble: " + e.Message); SetState("Bluetooth is off"); }
        finally { startGate.Release(); }
    }

    void Stop()
    {
        try { watcher?.Stop(); } catch { }
        watcher = null;
        try { provider?.StopAdvertising(); } catch { }
        provider = null;
        foreach (var l in links.Values) try { l.Service.Device.Dispose(); } catch { }
        links.Clear();
    }

    void OnAdvertisement(BluetoothLEAdvertisementWatcher w, BluetoothLEAdvertisementReceivedEventArgs e)
    {
        foreach (var sec in e.Advertisement.DataSections)
        {
            if (sec.DataType != 0x21 || sec.Data.Length < 16 + 8) continue; // service data, 128-bit UUID
            var d = sec.Data.ToArray();
            // UUIDs are little-endian in advertisements.
            var uuid = d[..16].Reverse().ToArray();
            if (!uuid.SequenceEqual(ServiceUuid.ToByteArray(bigEndian: true))) continue;
            if (!d.AsSpan(16, 4).SequenceEqual(tag)) continue;           // someone else's BlueHop
            var dev = Convert.ToHexString(d, 20, 4);
            if (dev == Convert.ToHexString(selfHash)) continue;
            nearby[dev] = (e.BluetoothAddress, DateTime.UtcNow);
        }
    }

    IEnumerable<ulong> Fresh() => nearby.Values.Where(v => DateTime.UtcNow - v.seen < TimeSpan.FromSeconds(30)).Select(v => v.addr);

    /// <summary>True if this device's BlueHop advertisement was heard recently.</summary>
    public bool IsNearby(string peerId) =>
        nearby.TryGetValue(Convert.ToHexString(HashOf(peerId)), out var v) && DateTime.UtcNow - v.seen < TimeSpan.FromSeconds(30);

    public void SendAll(string packet) { foreach (var a in Fresh()) _ = Write(a, packet); }

    public void Send(string peerId, string packet)
    {
        if (nearby.TryGetValue(Convert.ToHexString(HashOf(peerId)), out var v) && DateTime.UtcNow - v.seen < TimeSpan.FromSeconds(30))
            _ = Write(v.addr, packet);
    }

    async Task Write(ulong addr, string packet)
    {
        if (!enabled) return;
        var data = Encoding.UTF8.GetBytes(packet);
        var id = (ushort)Interlocked.Increment(ref msgId);
        var gate = locks.GetOrAdd(addr, _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync();
        try
        {
            var ch = await Link(addr);
            if (ch == null) return;
            // Each chunk must fit one ATT packet (no long writes): MTU - 3 bytes ATT header - 4 bytes ours.
            int per = 16;
            try { per = Math.Clamp(ch.Service.Session.MaxPduSize - 7, 16, ChunkData); } catch { }
            int count = (data.Length + per - 1) / per;
            if (count > 255) return;
            for (int i = 0; i < count; i++)
            {
                var part = data.AsSpan(i * per, Math.Min(per, data.Length - i * per));
                byte[] chunk = [(byte)id, (byte)(id >> 8), (byte)i, (byte)count, .. part];
                var r = await ch.WriteValueWithResultAsync(chunk.AsBuffer(), GattWriteOption.WriteWithResponse);
                if (r.Status != GattCommunicationStatus.Success) { Drop(addr); return; }
            }
        }
        catch (Exception e) { Log.Write($"ble write: {e.Message}"); Drop(addr); }
        finally { gate.Release(); }
    }

    async Task<GattCharacteristic?> Link(ulong addr)
    {
        if (links.TryGetValue(addr, out var c)) return c;
        var dev = await BluetoothLEDevice.FromBluetoothAddressAsync(addr);
        if (dev == null) return null;
        var svc = await dev.GetGattServicesForUuidAsync(ServiceUuid, BluetoothCacheMode.Uncached);
        if (svc.Status != GattCommunicationStatus.Success || svc.Services.Count == 0) { dev.Dispose(); return null; }
        var chs = await svc.Services[0].GetCharacteristicsForUuidAsync(MessageUuid, BluetoothCacheMode.Uncached);
        if (chs.Status != GattCommunicationStatus.Success || chs.Characteristics.Count == 0) { dev.Dispose(); return null; }
        return links[addr] = chs.Characteristics[0];
    }

    void Drop(ulong addr)
    {
        if (links.TryRemove(addr, out var c)) try { c.Service.Device.Dispose(); } catch { }
    }

    async void OnWrite(GattLocalCharacteristic sender, GattWriteRequestedEventArgs args)
    {
        using var deferral = args.GetDeferral();
        try
        {
            var req = await args.GetRequestAsync();
            if (req == null) return;
            var v = req.Value.ToArray();
            if (req.Option == GattWriteOption.WriteWithResponse) req.Respond();
            if (v.Length < 5) return;
            int id = v[0] | (v[1] << 8), idx = v[2], count = v[3];
            if (count == 0 || idx >= count) return;
            var key = args.Session.DeviceId.Id + "/" + id;
            var parts = partial.GetOrAdd(key, _ => new byte[]?[count]);
            if (parts.Length != count) return;
            parts[idx] = v[4..];
            if (parts.Any(p => p == null)) return;
            partial.TryRemove(key, out _);
            deliver(Encoding.UTF8.GetString(parts.SelectMany(p => p!).ToArray()));
            if (partial.Count > 64) partial.Clear(); // drop stale halves
        }
        catch (Exception e) { Log.Write("ble read: " + e.Message); }
    }

    public void Dispose() => Stop();
}
