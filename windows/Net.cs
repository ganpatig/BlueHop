using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;

namespace BlueHop;

/// <summary>How a message reached us (or the best way to reach a device).</summary>
public enum Via { Wifi, Bluetooth, Internet }

/// <summary>
/// BlueHop messaging (identical on Android). Every message is one signed packet:
///   "BH1 " + hex(HMAC-SHA256(key, json)) + " " + json,   key = SHA-256("bluehop-v1:" + normalized pair code)
/// and it travels over up to three paths at once; the receiver drops the copies (from + seq):
///   • Wi-Fi / LAN: UDP broadcast and unicast on port 47810
///   • Bluetooth LE: written to the other device's BlueHop GATT characteristic (see Ble.cs)
///   • Internet: an end-to-end encrypted relay topic on ntfy (see Relay.cs)
/// A message for one device carries "to"; everyone else ignores it.
/// </summary>
public sealed class Net : IDisposable
{
    public const int Port = 47810;
    readonly UdpClient udp;
    byte[] key;
    readonly HashSet<string> seen = new();
    readonly Queue<string> seenOrder = new();
    long seq = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
    DateTime lastRelayHello = DateTime.MinValue, lastBleHello = DateTime.MinValue;
    public string SelfId { get; }
    public Relay Relay { get; }
    public Ble Ble { get; }
    readonly Settings s;
    public event Action<JsonObject, Via, IPEndPoint?>? Received;
    /// <summary>A path just came up: say hello on it now instead of at the next interval.</summary>
    public event Action? PathUp;
    /// <summary>A network adapter came or went (Wi-Fi joined or lost, cable, sleep/wake).</summary>
    public event Action? NetworkChanged;
    System.Threading.Timer? netDebounce;
    /// <summary>The MACs of this device's headphones (to read the headphone hashes in beacons).</summary>
    public Func<IEnumerable<string>> LocalMacs = () => [];
    // Sender hash (as in beacons) -> device id, for every device we've heard from or met before.
    readonly System.Collections.Concurrent.ConcurrentDictionary<string, string> idByHash = new();

    string? IdOfHash(string hash)
    {
        if (idByHash.TryGetValue(hash, out var id)) return id;
        foreach (var k in s.KnownPeers.Keys.ToArray()) idByHash.TryAdd(Convert.ToHexString(Ble.HashOf(k)), k);
        return idByHash.TryGetValue(hash, out id) ? id : null;
    }

    void OnBeacon(byte[] b)
    {
        try
        {
            if (!s.UseBluetooth) return;
            var m = Beacon.Decode(key, Ble.TagFor(s.Code), SelfId, b, IdOfHash, LocalMacs());
            if (m != null) DeliverJson(m, Via.Bluetooth, null);
        }
        catch (Exception e) { Log.Write("beacon: " + e.Message); }
    }

    public Net(Settings settings)
    {
        s = settings;
        SelfId = s.Id;
        key = KeyFor(s.Code);
        udp = new UdpClient(AddressFamily.InterNetwork) { EnableBroadcast = true };
        udp.Client.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.ReuseAddress, true);
        udp.Client.Bind(new IPEndPoint(IPAddress.Any, Port));
        _ = Task.Run(ReceiveLoop);
        Relay = new Relay(p => Deliver(p, Via.Internet, null));
        Relay.StateChanged += () => { if (Relay.State == "Online") { lastRelayHello = DateTime.MinValue; PathUp?.Invoke(); } };
        Ble = new Ble(SelfId, p => Deliver(p, Via.Bluetooth, null));
        Ble.BeaconHeard += OnBeacon;
        NetworkChange.NetworkAddressChanged += (_, _) =>
            (netDebounce ??= new System.Threading.Timer(_ => { Log.Write($"network changed (local network {(HasLan() ? "up" : "down")})"); Relay.NetworkChanged(); NetworkChanged?.Invoke(); }))
            .Change(700, Timeout.Infinite);
        ApplySettings();
    }

    /// <summary>Pair code or path switches changed.</summary>
    public void ApplySettings()
    {
        key = KeyFor(s.Code);
        Relay.Configure(s.UseInternet ? s.RelayServer : null, s.Code);
        Ble.Configure(s.UseBluetooth, s.Code);
    }

    public static string NormalizeCode(string code) =>
        new string(code.ToUpperInvariant().Where(char.IsLetterOrDigit).ToArray());

    public static byte[] KeyFor(string code) =>
        SHA256.HashData(Encoding.UTF8.GetBytes("bluehop-v1:" + NormalizeCode(code)));

    public static string Encode(byte[] key, string json) =>
        "BH1 " + Convert.ToHexString(HMACSHA256.HashData(key, Encoding.UTF8.GetBytes(json))).ToLowerInvariant() + " " + json;

    public static string? Decode(byte[] key, string packet)
    {
        if (!packet.StartsWith("BH1 ") || packet.Length < 70) return null;
        var mac = packet.Substring(4, 64);
        var json = packet[69..];
        var expect = HMACSHA256.HashData(key, Encoding.UTF8.GetBytes(json));
        byte[] got;
        try { got = Convert.FromHexString(mac); } catch { return null; }
        return CryptographicOperations.FixedTimeEquals(expect, got) ? json : null;
    }

    string Pack(JsonObject m)
    {
        m["v"] = 1;
        m["from"] = SelfId;
        m["seq"] = Interlocked.Increment(ref seq);
        m["ts"] = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        return Encode(key, m.ToJsonString());
    }

    /// <summary>
    /// The "I'm here" message. Its short form is on air all the time as our Bluetooth beacon. Wi-Fi gets every one
    /// (cheap); the Bluetooth connection every 30 s (only for names and headphone lists; the beacon carries the
    /// state); the internet relay every 30 s, because the free relay allows only a few messages a minute.
    /// A change goes everywhere straight away.
    /// </summary>
    /// <summary>Some device can only be reached through the internet relay (or none is reachable yet).</summary>
    public Func<bool> RelayNeeded = () => true;
    readonly Dictionary<string, int> sentIds = new();

    public void Hello(JsonObject m, bool changed, int relaySeconds = 30, bool active = true)
    {
        Ble.SetBeaconState((JsonObject)m.DeepClone());
        var p = Pack(m);
        LanBroadcast(p);
        var now = DateTime.UtcNow;
        if (changed || now - lastBleHello > TimeSpan.FromSeconds(active ? 60 : 300)) { lastBleHello = now; Ble.SendAll(p); }
        // The relay only when it's actually needed: like iCloud for AirPods, not a heartbeat for nearby devices.
        if (RelayNeeded() && ((changed && Relay.HasSpare && now - lastRelayHello > TimeSpan.FromSeconds(60)) || now - lastRelayHello > TimeSpan.FromSeconds(relaySeconds))
            && Relay.Publish(p)) lastRelayHello = now;
    }

    /// <summary>Wi-Fi path on and this PC on a network with a router (not just virtual adapters).</summary>
    public bool LanUp => s.UseWifi && HasLan();

    static bool HasLan()
    {
        try
        {
            return NetworkInterface.GetAllNetworkInterfaces().Any(ni =>
                ni.OperationalStatus == OperationalStatus.Up && ni.NetworkInterfaceType is not (NetworkInterfaceType.Loopback or NetworkInterfaceType.Tunnel)
                && ni.GetIPProperties().GatewayAddresses.Any(g => g.Address.AddressFamily == AddressFamily.InterNetwork && !g.Address.Equals(IPAddress.Any)));
        }
        catch { return true; }
    }

    /// <summary>A hello to one device on one path only (to answer a device that just appeared on that path).</summary>
    public void HelloVia(JsonObject m, Peer to, Via via)
    {
        m["to"] = to.Id;
        var p = Pack(m);
        if (via == Via.Wifi && s.UseWifi && to.Lan is { } ep)
        {
            var bytes = Encoding.UTF8.GetBytes(p);
            try { udp.Send(bytes, bytes.Length, new IPEndPoint(ep.Address, Port)); } catch { }
        }
        else if (via == Via.Internet && Relay.HasSpare && !to.Fresh(Via.Bluetooth) && !to.Fresh(Via.Wifi)) Relay.Publish(p);
    }

    /// <summary>To everyone, on every path.</summary>
    public void Broadcast(JsonObject m)
    {
        var p = Pack(m);
        Ble.QueueBeacon((JsonObject)m.DeepClone());
        LanBroadcast(p);
        Ble.SendAll(p);
        if (RelayNeeded()) Relay.Publish(p, essential: true);
    }

    /// <summary>To one device, on every path that can reach it.</summary>
    public void Send(JsonObject m, Peer to)
    {
        m["to"] = to.Id;
        var p = Pack(m);
        Ble.QueueBeacon((JsonObject)m.DeepClone());
        var bytes = Encoding.UTF8.GetBytes(p);
        if (!s.UseWifi) { }
        else if (to.Lan is { } ep && to.Fresh(Via.Wifi)) try { udp.Send(bytes, bytes.Length, new IPEndPoint(ep.Address, Port)); } catch { }
        else LanBroadcast(p);
        Ble.Send(to.Id, p);
        // Through the relay when Bluetooth and Wi-Fi don't reach it, or when this is a retry (no answer yet).
        bool retry = false;
        if ((string?)m["id"] is { } mid) lock (sentIds) { retry = sentIds.TryGetValue(mid, out var n) && n > 0; sentIds[mid] = 1; if (sentIds.Count > 200) sentIds.Clear(); }
        if (to.NeedsRelay || retry) Relay.Publish(p, essential: true);
    }

    void LanBroadcast(string packet)
    {
        if (!s.UseWifi) return;
        var bytes = Encoding.UTF8.GetBytes(packet);
        foreach (var addr in BroadcastAddresses())
            try { udp.Send(bytes, bytes.Length, new IPEndPoint(addr, Port)); } catch { }
    }

    static IEnumerable<IPAddress> BroadcastAddresses()
    {
        yield return IPAddress.Broadcast;
        foreach (var ni in NetworkInterface.GetAllNetworkInterfaces())
        {
            if (ni.OperationalStatus != OperationalStatus.Up || ni.NetworkInterfaceType == NetworkInterfaceType.Loopback) continue;
            foreach (var ua in ni.GetIPProperties().UnicastAddresses)
            {
                if (ua.Address.AddressFamily != AddressFamily.InterNetwork || ua.IPv4Mask == null) continue;
                var ip = ua.Address.GetAddressBytes();
                var mask = ua.IPv4Mask.GetAddressBytes();
                var b = new byte[4];
                for (int i = 0; i < 4; i++) b[i] = (byte)(ip[i] | ~mask[i]);
                yield return new IPAddress(b);
            }
        }
    }

    async Task ReceiveLoop()
    {
        while (true)
        {
            UdpReceiveResult r;
            try { r = await udp.ReceiveAsync(); }
            catch (ObjectDisposedException) { return; }
            catch { continue; }
            if (s.UseWifi) Deliver(Encoding.UTF8.GetString(r.Buffer), Via.Wifi, r.RemoteEndPoint);
        }
    }

    /// <summary>Check, de-duplicate and hand on a packet from any path.</summary>
    void Deliver(string packet, Via via, IPEndPoint? ep)
    {
        try
        {
            var json = Decode(key, packet);
            if (json == null || JsonNode.Parse(json) is not JsonObject m) return;
            DeliverJson(m, via, ep);
        }
        catch (Exception e) { Log.Write("recv: " + e.Message); }
    }

    void DeliverJson(JsonObject m, Via via, IPEndPoint? ep)
    {
        try
        {
            var from = (string?)m["from"];
            if (from == null || from == SelfId) return;
            idByHash[Convert.ToHexString(Ble.HashOf(from))] = from;
            if ((string?)m["to"] is { } to && to != SelfId) return;
            long ts = (long?)m["ts"] ?? 0;
            if (Math.Abs(DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() - ts) > 120_000) return;
            // Note the path even for a duplicate: it tells us this device is reachable that way too.
            var id = from + ":" + (long?)m["seq"];
            bool dup;
            lock (seen)
            {
                dup = !seen.Add(id);
                if (!dup)
                {
                    seenOrder.Enqueue(id);
                    while (seenOrder.Count > 4000) seen.Remove(seenOrder.Dequeue());
                }
            }
            if (dup) m["dup"] = true;
            Received?.Invoke(m, via, ep);
        }
        catch (Exception e) { Log.Write("recv: " + e.Message); }
    }

    public void Dispose() { udp.Dispose(); Relay.Dispose(); Ble.Dispose(); }
}
