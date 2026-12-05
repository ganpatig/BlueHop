using System.Collections.Concurrent;
using System.Runtime.InteropServices.WindowsRuntime;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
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
    BluetoothLEAdvertisementPublisher? publisher;
    readonly ConcurrentDictionary<string, (ulong addr, BluetoothAddressType type, DateTime seen)> nearby = new();
    readonly ConcurrentDictionary<ulong, DateTime> failedUntil = new();
    readonly ConcurrentDictionary<ulong, DateTime> lastUse = new();
    readonly ConcurrentDictionary<ulong, GattCharacteristic> links = new();
    readonly ConcurrentDictionary<ulong, SemaphoreSlim> locks = new();
    readonly ConcurrentDictionary<string, byte[]?[]> partial = new();
    int msgId;
    readonly SemaphoreSlim startGate = new(1, 1);

    public string State { get; private set; } = "Off";
    public event Action? StateChanged;
    /// <summary>A BlueHop beacon (24 bytes, our group tag) was heard.</summary>
    public event Action<byte[]>? BeaconHeard;

    // ---- beacon (connectionless) ----
    byte[] key = new byte[32];
    ushort beaconSeq = (ushort)Random.Shared.Next(0x10000);
    JsonObject? stateMsg;
    byte[]? statePayload;
    readonly Queue<JsonObject> beaconQueue = new();
    (byte[] payload, DateTime since)? showing;
    byte[]? advertised;
    System.Threading.Timer? beaconTimer;
    /// <summary>How long a message beacon stays on air: phones scan in ~1 s windows every ~4 s.</summary>
    static readonly TimeSpan HoldMessage = TimeSpan.FromSeconds(5);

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
        key = Net.KeyFor(code);
        lock (beaconQueue) { statePayload = null; beaconQueue.Clear(); showing = null; advertised = null; }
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

            watcher = new BluetoothLEAdvertisementWatcher { ScanningMode = BluetoothLEScanningMode.Passive }; // our data is in the advert itself: no scan requests needed
            watcher.Received += OnAdvertisement;
            watcher.Stopped += OnWatcherStopped;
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
            // The GATT server's own advertisement (for the connection-based link). Flags + 128-bit UUID + service data
            // overflow 31 bytes, so the service data rides in the scan response; the beacon below also says who we are,
            // and phones try every address they heard for this PC.
            byte[] sd0 = [.. tag, .. selfHash];
            provider.StartAdvertising(new GattServiceProviderAdvertisingParameters { IsConnectable = true, IsDiscoverable = true, ServiceData = sd0.AsBuffer() });
            beaconTimer ??= new System.Threading.Timer(_ => BeaconTick(), null, 0, 500);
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
        try { publisher?.Stop(); } catch { }
        publisher = null;
        advertised = null;
        foreach (var l in links.Values) try { l.Service.Device.Dispose(); } catch { }
        links.Clear();
    }

    /// <summary>Our current state (from the hello message); goes on air whenever no message beacon is showing.</summary>
    public void SetBeaconState(JsonObject hello)
    {
        if (!enabled) return;
        lock (beaconQueue)
        {
            // Same content: keep the same beacon (receivers drop repeats by seq).
            var probe = Beacon.Encode(key, tag, selfId, 0, hello);
            var old = stateMsg == null ? null : Beacon.Encode(key, tag, selfId, 0, stateMsg);
            if (statePayload != null && probe != null && old != null && probe.AsSpan(10, 10).SequenceEqual(old.AsSpan(10, 10))) return;
            stateMsg = hello;
            statePayload = Beacon.Encode(key, tag, selfId, ++beaconSeq, hello);
        }
    }

    /// <summary>A handoff message: on air for a few seconds, then the next one, then our state again.</summary>
    public void QueueBeacon(JsonObject m)
    {
        if (!enabled) return;
        lock (beaconQueue)
        {
            if (beaconQueue.Count > 8) beaconQueue.Dequeue();
            beaconQueue.Enqueue(m);
        }
        BeaconTick();
    }

    void BeaconTick()
    {
        try
        {
            if (!enabled || State != "On") return;
            byte[]? want;
            lock (beaconQueue)
            {
                if (showing is { } sh && DateTime.UtcNow - sh.since < HoldMessage) want = sh.payload;
                else if (beaconQueue.TryDequeue(out var m) && Beacon.Encode(key, tag, selfId, ++beaconSeq, m) is { } p)
                {
                    showing = (p, DateTime.UtcNow);
                    want = p;
                }
                else { showing = null; want = statePayload; }
                if (want == null || (advertised != null && want.SequenceEqual(advertised))) return;
                advertised = want;
            }
            // Windows can't change a running advertisement: replace it.
            try { publisher?.Stop(); } catch { }
            var adv = new BluetoothLEAdvertisement();
            adv.ManufacturerData.Add(new BluetoothLEManufacturerData(Beacon.Company, want.AsBuffer()));
            var pub = new BluetoothLEAdvertisementPublisher(adv);
            pub.StatusChanged += (p, e) =>
            {
                if (e.Status == BluetoothLEAdvertisementPublisherStatus.Aborted) { Log.Write($"ble beacon: {e.Error}"); lock (beaconQueue) advertised = null; }
            };
            pub.Start();
            publisher = pub;
        }
        catch (Exception e) { Log.Write("ble beacon: " + e.Message); lock (beaconQueue) advertised = null; }
    }

    void OnAdvertisement(BluetoothLEAdvertisementWatcher w, BluetoothLEAdvertisementReceivedEventArgs e)
    {
        foreach (var md in e.Advertisement.ManufacturerData)
        {
            if (md.CompanyId != Beacon.Company || md.Data.Length != Beacon.Size) continue;
            var b = md.Data.ToArray();
            if (b.AsSpan(0, 4).SequenceEqual(tag)) BeaconHeard?.Invoke(b);
        }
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
            if (!nearby.TryGetValue(dev, out var old) || DateTime.UtcNow - old.seen > TimeSpan.FromSeconds(30) || old.addr != e.BluetoothAddress)
                Log.Write($"ble: heard device {dev} ({e.BluetoothAddressType}, {e.RawSignalStrengthInDBm} dBm)");
            nearby[dev] = (e.BluetoothAddress, e.BluetoothAddressType, DateTime.UtcNow);
        }
    }

    void OnWatcherStopped(BluetoothLEAdvertisementWatcher w, BluetoothLEAdvertisementWatcherStoppedEventArgs e)
    {
        // Windows stops the scan when Bluetooth is switched off or the radio is busy: start again.
        if (!enabled || w != watcher) return;
        Log.Write($"ble scan stopped: {e.Error}");
        _ = Task.Delay(5000).ContinueWith(_ => { if (enabled && w == watcher) _ = Restart(); });
    }

    IEnumerable<(ulong addr, BluetoothAddressType type)> Fresh() =>
        nearby.Values.Where(v => DateTime.UtcNow - v.seen < TimeSpan.FromSeconds(30)).Select(v => (v.addr, v.type));

    /// <summary>True if this device's BlueHop advertisement was heard recently.</summary>
    public bool IsNearby(string peerId) =>
        nearby.TryGetValue(Convert.ToHexString(HashOf(peerId)), out var v) && DateTime.UtcNow - v.seen < TimeSpan.FromSeconds(30);

    public void SendAll(string packet)
    {
        // Let go of links nobody used for a while (e.g. a phone that moved to a new private address).
        foreach (var a in links.Keys)
            if (!lastUse.TryGetValue(a, out var t) || DateTime.UtcNow - t > TimeSpan.FromSeconds(90)) Drop(a);
        foreach (var (a, t) in Fresh()) _ = Write(a, t, packet);
    }

    public void Send(string peerId, string packet)
    {
        if (nearby.TryGetValue(Convert.ToHexString(HashOf(peerId)), out var v) && DateTime.UtcNow - v.seen < TimeSpan.FromSeconds(30))
            _ = Write(v.addr, v.type, packet);
    }

    async Task Write(ulong addr, BluetoothAddressType type, string packet)
    {
        if (!enabled) return;
        // A device that just failed to connect is skipped for a while (the message still goes by Wi-Fi / internet),
        // so failing connects don't pile up behind each other.
        if (failedUntil.TryGetValue(addr, out var until) && DateTime.UtcNow < until) return;
        var queued = DateTime.UtcNow;
        var gate = locks.GetOrAdd(addr, _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync();
        try
        {
            for (int attempt = 0; attempt < 2; attempt++)
            {
                // Messages are only worth sending while fresh (they expire after 2 minutes anyway, hellos repeat).
                if (DateTime.UtcNow - queued > TimeSpan.FromSeconds(8)) return;
                if (await WriteOnce(addr, type, packet)) { failedUntil.TryRemove(addr, out _); return; }
                Drop(addr);
            }
            failedUntil[addr] = DateTime.UtcNow.AddSeconds(10);
        }
        finally { gate.Release(); }
    }

    async Task<bool> WriteOnce(ulong addr, BluetoothAddressType type, string packet)
    {
        var data = Encoding.UTF8.GetBytes(packet);
        var id = (ushort)Interlocked.Increment(ref msgId);
        try
        {
            var ch = await Link(addr, type);
            if (ch == null) return false;
            // Each chunk must fit one ATT packet (no long writes): MTU - 3 bytes ATT header - 4 bytes ours.
            int per = 16;
            try { per = Math.Clamp(ch.Service.Session.MaxPduSize - 7, 16, ChunkData); } catch { }
            int count = (data.Length + per - 1) / per;
            if (count > 255) return true;
            for (int i = 0; i < count; i++)
            {
                var part = data.AsSpan(i * per, Math.Min(per, data.Length - i * per));
                byte[] chunk = [(byte)id, (byte)(id >> 8), (byte)i, (byte)count, .. part];
                var r = await ch.WriteValueWithResultAsync(chunk.AsBuffer(), GattWriteOption.WriteWithResponse).AsTask().WaitAsync(TimeSpan.FromSeconds(5));
                if (r.Status != GattCommunicationStatus.Success) { Log.Write($"ble write {addr:X12}: {r.Status}"); return false; }
            }
            lastUse[addr] = DateTime.UtcNow;
            return true;
        }
        catch (Exception e) { Log.Write($"ble write {addr:X12}: {e.Message}"); return false; }
    }

    async Task<GattCharacteristic?> Link(ulong addr, BluetoothAddressType type)
    {
        if (links.TryGetValue(addr, out var c)) return c;
        // Phones advertise from a random (private) address: connecting needs the address type too.
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(8));
        BluetoothLEDevice? dev = null;
        try
        {
            dev = await BluetoothLEDevice.FromBluetoothAddressAsync(addr, type).AsTask(cts.Token);
            if (dev == null) { Log.Write($"ble link {addr:X12}: device not found"); return null; }
            var svc = await dev.GetGattServicesForUuidAsync(ServiceUuid, BluetoothCacheMode.Uncached).AsTask(cts.Token);
            if (svc.Status != GattCommunicationStatus.Success || svc.Services.Count == 0) { Log.Write($"ble link {addr:X12}: services {svc.Status}"); dev.Dispose(); return null; }
            var chs = await svc.Services[0].GetCharacteristicsForUuidAsync(MessageUuid, BluetoothCacheMode.Uncached).AsTask(cts.Token);
            if (chs.Status != GattCommunicationStatus.Success || chs.Characteristics.Count == 0) { Log.Write($"ble link {addr:X12}: characteristic {chs.Status}"); dev.Dispose(); return null; }
            // Keep the link up between messages; otherwise Windows drops it after a few idle seconds and every
            // message pays for a fresh connect.
            try { svc.Services[0].Session.MaintainConnection = true; } catch { }
            Log.Write($"ble link {addr:X12}: up");
            return links[addr] = chs.Characteristics[0];
        }
        catch (Exception e) { Log.Write($"ble link {addr:X12}: {e.Message}"); dev?.Dispose(); return null; }
    }

    void Drop(ulong addr)
    {
        if (links.TryRemove(addr, out var c))
            try { c.Service.Session.MaintainConnection = false; c.Service.Device.Dispose(); } catch { }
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

    public void Dispose() { beaconTimer?.Dispose(); Stop(); }
}
