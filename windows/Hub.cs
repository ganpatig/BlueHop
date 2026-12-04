using System.Net;
using System.Text.Json.Nodes;

namespace BlueHop;

public sealed class Peer
{
    public required string Id;
    public string Name = "";
    public string Plat = "";
    public IPEndPoint? Lan;
    public Dictionary<string, (string name, bool connected)> Headsets = new();
    public bool Playing;
    public DateTime LastWifi = DateTime.MinValue, LastBluetooth = DateTime.MinValue, LastInternet = DateTime.MinValue;
    public bool Has(string mac) => Headsets.TryGetValue(mac, out var h) && h.connected;

    /// <summary>Hellos come every 2 s on Wi-Fi, 5 s on Bluetooth and 30 s through the internet relay.</summary>
    public bool Fresh(Via v) => v switch
    {
        Via.Wifi => DateTime.UtcNow - LastWifi < TimeSpan.FromSeconds(8),
        Via.Bluetooth => DateTime.UtcNow - LastBluetooth < TimeSpan.FromSeconds(16),
        _ => DateTime.UtcNow - LastInternet < TimeSpan.FromSeconds(75),
    };
    public bool Online => Fresh(Via.Wifi) || Fresh(Via.Bluetooth) || Fresh(Via.Internet);
    public string PathName => Best switch { Via.Wifi => "Wi-Fi", Via.Bluetooth => "Bluetooth", _ => "Internet" };
    /// <summary>The fastest path that currently reaches this device.</summary>
    public Via Best => Fresh(Via.Wifi) ? Via.Wifi : Fresh(Via.Bluetooth) ? Via.Bluetooth : Via.Internet;
}

/// <summary>
/// The handoff logic. A device that wants the headphones asks the device that has them to pause and let go,
/// then connects them itself. Headphones with native multipoint stay connected to both; only the pause happens.
/// </summary>
public sealed class Hub : IDisposable
{
    readonly Settings s;
    readonly Net net;
    readonly object gate = new();
    readonly Dictionary<string, Peer> peers = new();
    readonly Dictionary<string, TaskCompletionSource<string>> pending = new();
    List<Headset> local = new();
    readonly bool[] loud = new bool[8];
    int loudIdx;
    DateTime lastLoud = DateTime.MinValue, suppressUntil = DateTime.MinValue, lastFreeTry = DateTime.MinValue, lastQuiet = DateTime.MinValue, lostAt = DateTime.MinValue;
    bool working;
    (string mac, DateTime at) busyFor = ("", DateTime.MinValue);
    readonly System.Threading.Timer timer;
    readonly Dictionary<string, string?> handledWants = new();
    int ticks;

    public event Action? Changed;
    /// <summary>title, text, action when the notification is clicked (may be null)</summary>
    public event Action<string, string, Action?>? Notify;
    public string Status { get; private set; } = "Starting…";
    public bool Busy => working;
    /// <summary>Settings changed (name, headphones, auto): tell the others and redraw.</summary>
    public void Touch() { SendHello(true); UpdateStatus(); Changed?.Invoke(); }

    public Hub(Settings settings)
    {
        s = settings;
        net = new Net(s);
        net.Received += OnMessage;
        net.Relay.StateChanged += () => Changed?.Invoke();
        net.PathUp += () => SendHello(true);
        net.Ble.StateChanged += () => Changed?.Invoke();
        timer = new System.Threading.Timer(_ => Tick(), null, 0, 250);
    }

    public void CodeChanged() { net.ApplySettings(); lock (gate) peers.Clear(); Changed?.Invoke(); }
    /// <summary>Bluetooth / internet switches changed.</summary>
    public void PathsChanged() { net.ApplySettings(); Changed?.Invoke(); }
    public string InternetState => net.Relay.State;
    public string BluetoothState => net.Ble.State;

    public IReadOnlyList<Headset> LocalHeadsets { get { lock (gate) return local.ToList(); } }
    public IReadOnlyList<Peer> Peers { get { lock (gate) return peers.Values.Where(p => p.Online && p.Name != "").ToList(); } }
    /// <summary>A call on this PC (an app has the microphone open).</summary>
    public bool InCall { get; private set; }
    public bool PlayingHere => DateTime.UtcNow - lastLoud < TimeSpan.FromSeconds(3);

    public Headset? Selected
    {
        get
        {
            lock (gate)
            {
                var h = local.FirstOrDefault(x => x.Mac == s.HeadsetMac);
                if (h != null) return h;
                // No choice yet: prefer headphones the other devices also know.
                return local.FirstOrDefault(x => peers.Values.Any(p => p.Headsets.ContainsKey(x.Mac))) ?? local.FirstOrDefault();
            }
        }
    }

    public Peer? OwnerOf(string mac) => Peers.FirstOrDefault(p => p.Has(mac));

    void Tick()
    {
        try
        {
            ticks++;
            // ~2 s window of output level: "playing" means sound most of that time, so notification blips don't count.
            loud[loudIdx++ % loud.Length] = BtAudio.DefaultOutputPeak() > 0.004f;
            bool sustained = loud.Count(x => x) >= 6;
            if (sustained) lastLoud = DateTime.UtcNow; else lastQuiet = DateTime.UtcNow;

            if (ticks % 4 == 1)
            {
                // A call starting here takes the headphones, even from a device that's playing (but not from one on a call).
                var mic = Calls.MicInUseBy();
                bool callNow = mic != null;
                if (callNow != InCall)
                {
                    InCall = callNow;
                    Log.Write(callNow ? $"call: microphone in use by {mic}" : "call: ended");
                    SendHello(true);
                    if (callNow && s.Auto && Selected is { Connected: false }) _ = Request(force: true, call: true);
                }
                var now = BtAudio.List();
                bool changed;
                lock (gate)
                {
                    changed = !now.Select(h => (h.Mac, h.Connected)).SequenceEqual(local.Select(h => (h.Mac, h.Connected)));
                    local = now;
                }
                if (changed || ticks % 8 == 1) SendHello(changed);
                if (changed) Changed?.Invoke();
                UpdateStatus();
            }
            if (sustained) AutoSwitch();
        }
        catch (Exception e) { Log.Write("tick: " + e); }
    }

    void UpdateStatus()
    {
        var h = Selected;
        string st;
        if (h == null) st = "No Bluetooth headphones paired with this PC";
        else if (h.Connected) st = $"{h.Name}: connected here";
        else if (OwnerOf(h.Mac) is { } o) st = $"{h.Name}: on {o.Name}";
        else st = $"{h.Name}: not connected";
        if (st != Status) { Status = st; Changed?.Invoke(); }
    }

    void AutoSwitch()
    {
        if (!s.Auto || working || DateTime.UtcNow < suppressUntil) return;
        var h = Selected;
        if (h == null || h.Connected) return;
        var owner = OwnerOf(h.Mac);
        if (owner == null)
        {
            // Free headphones: try every 15 s so they come back soon after you're in range again.
            // On Windows a try is only a connect request; nothing else on the PC is disturbed.
            if (DateTime.UtcNow - lastFreeTry < TimeSpan.FromSeconds(15)) return;
            lastFreeTry = DateTime.UtcNow;
        }
        else if (lostAt > lastQuiet)
        {
            // We gave them away and our sound never stopped (something that can't be paused): don't pull them
            // straight back. Sound that starts again after a pause is a new reason, and takes them.
            return;
        }
        Log.Write($"auto: sound playing here, taking {h.Name}");
        // Like AirPods: the device that starts playing gets the headphones, even from one that's playing too.
        _ = Request(force: owner != null, auto: true);
    }

    /// <summary>Bring the selected headphones to this PC.</summary>
    public async Task Request(bool force, bool auto = false, bool call = false)
    {
        var h = Selected;
        if (h == null) { Notify?.Invoke("No headphones", "Pair your headphones with this PC in Bluetooth settings first.", null); return; }
        lock (gate) { if (working) return; working = true; }
        try
        {
            if (h.Connected)
            {
                // Multipoint headphones already connected here: just pause the other devices.
                net.Broadcast(new JsonObject { ["type"] = "want", ["h"] = h.Mac, ["connected"] = true, ["force"] = force, ["id"] = Guid.NewGuid().ToString("N") });
                return;
            }
            var owners = Peers.Where(p => p.Has(h.Mac)).ToList();
            foreach (var o in owners)
            {
                var id = Guid.NewGuid().ToString("N");
                var tcs = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
                lock (gate) pending[id] = tcs;
                var msg = new JsonObject { ["type"] = "want", ["h"] = h.Mac, ["force"] = force, ["auto"] = auto, ["call"] = call, ["id"] = id };
                SetStatus($"Asking {o.Name} for {h.Name}…");
                for (int i = 0; i < 3 && !tcs.Task.IsCompleted; i++)
                {
                    net.Send((JsonObject)msg.DeepClone(), o);
                    // Over the internet relay a reply takes a second or two longer.
                    var wait = o.Best == Via.Internet ? (i == 2 ? 8000 : 2500) : (i == 2 ? 6000 : 700);
                    await Task.WhenAny(tcs.Task, Task.Delay(wait));
                }
                lock (gate) pending.Remove(id);
                if (tcs.Task.IsCompleted && tcs.Task.Result == "busy")
                {
                    busyFor = (h.Mac, DateTime.UtcNow);
                    Notify?.Invoke(auto || call ? $"{o.Name} is on a call" : $"{h.Name} are playing on {o.Name}",
                        auto || call ? $"{h.Name} stay there until it ends. Click to take them now." : "Click to move them here anyway.", () => _ = Request(force: true));
                    return;
                }
            }
            SetStatus($"Connecting {h.Name}…");
            // An automatic try for headphones nobody has (maybe still away or in the case) is one quiet attempt.
            bool quiet = !force && owners.Count == 0;
            // An automatic switch says nothing when it works (the tray icon shows it); a click gets a confirmation.
            if (await ConnectLocal(h.Mac, attempts: quiet ? 1 : 3)) { if (!auto && !call) Notify?.Invoke($"{h.Name} connected", "Audio now plays here.", null); }
            else if (!quiet) Notify?.Invoke($"Couldn't connect {h.Name}", owners.Count == 0
                ? "Make sure they're out of the case and not in use by a device without BlueHop."
                : "They didn't connect. Try again in a moment.", () => _ = Request(force: true));
        }
        catch (Exception e) { Log.Write("request: " + e); }
        finally { lock (gate) working = false; UpdateStatus(); }
    }

    /// <summary>Let go of the selected headphones (so another device can take them).</summary>
    public async Task Release()
    {
        var h = Selected;
        if (h == null || !h.Connected) return;
        await DisconnectLocal(h.Mac);
    }

    async Task<bool> ConnectLocal(string mac, int attempts = 3)
    {
        for (int attempt = 0; attempt < attempts; attempt++)
        {
            if (Find(mac) == null) return false;
            if (await BtAudio.ConnectAsync(mac, deep: attempt > 0)) { RefreshNow(); return true; }
        }
        RefreshNow();
        return false;
    }

    async Task<bool> DisconnectLocal(string mac)
    {
        suppressUntil = DateTime.UtcNow.AddSeconds(15);
        await Media.PauseAll();
        bool ok = await BtAudio.DisconnectAsync(mac);
        RefreshNow();
        return ok;
    }

    static Headset? Find(string mac) => BtAudio.List().FirstOrDefault(x => x.Mac == mac);

    void RefreshNow()
    {
        lock (gate) local = BtAudio.List();
        SendHello(true);
        Changed?.Invoke();
    }

    void SetStatus(string st) { Status = st; Changed?.Invoke(); }

    void SendHello(bool changed = false)
    {
        var hs = new JsonArray();
        foreach (var h in LocalHeadsets) hs.Add(new JsonObject { ["h"] = h.Mac, ["n"] = h.Name, ["c"] = h.Connected });
        net.Hello(new JsonObject { ["type"] = "hello", ["name"] = s.Name, ["plat"] = "windows", ["playing"] = PlayingHere, ["call"] = InCall, ["hs"] = hs }, changed);
    }

    void OnMessage(JsonObject m, Via via, IPEndPoint? from)
    {
        var type = (string?)m["type"];
        var id = (string)m["from"]!;
        Peer p;
        lock (gate)
        {
            if (!peers.TryGetValue(id, out p!)) peers[id] = p = new Peer { Id = id };
            var now = DateTime.UtcNow;
            switch (via)
            {
                case Via.Wifi: p.LastWifi = now; p.Lan = from; break;
                case Via.Bluetooth: p.LastBluetooth = now; break;
                default: p.LastInternet = now; break;
            }
        }
        if (m["dup"] != null) return; // same message by another path: only its path mattered
        switch (type)
        {
            case "hello":
                bool isNew = p.Name == "";
                p.Name = (string?)m["name"] ?? "Device";
                p.Plat = (string?)m["plat"] ?? "";
                p.Playing = (bool?)m["playing"] ?? false;
                var hs = new Dictionary<string, (string, bool)>();
                if (m["hs"] is JsonArray arr)
                    foreach (var n in arr.OfType<JsonObject>())
                        hs[((string?)n["h"] ?? "").ToUpperInvariant()] = ((string?)n["n"] ?? "", (bool?)n["c"] ?? false);
                lock (gate) p.Headsets = hs;
                if (isNew) { Log.Write($"peer {p.Name} ({p.Plat}) via {via}"); SendHello(true); }
                UpdateStatus();
                Changed?.Invoke();
                break;
            case "want":
                _ = OnWant(m, p);
                break;
            case "freed":
                // The other device gave the headphones up after saying it was busy: take them now.
                var fm = ((string?)m["h"] ?? "").ToUpperInvariant();
                if (busyFor.mac == fm && DateTime.UtcNow - busyFor.at < TimeSpan.FromMinutes(2))
                {
                    busyFor = ("", DateTime.MinValue);
                    _ = Request(force: true);
                }
                break;
            case "released" or "busy":
                var rid = (string?)m["id"] ?? "";
                TaskCompletionSource<string>? tcs;
                lock (gate) pending.TryGetValue(rid, out tcs);
                tcs?.TrySetResult(type);
                break;
        }
    }

    async Task OnWant(JsonObject m, Peer p)
    {
        var mac = ((string?)m["h"] ?? "").ToUpperInvariant();
        var reqId = (string?)m["id"] ?? "";
        bool force = (bool?)m["force"] ?? false, call = (bool?)m["call"] ?? false;
        // The asker repeats a request until it hears back: handle it once, and just answer the repeats.
        lock (handledWants)
        {
            if (handledWants.TryGetValue(reqId, out var answer))
            {
                if (answer != null) net.Send(new JsonObject { ["type"] = answer, ["h"] = mac, ["id"] = reqId }, p);
                return;
            }
            handledWants[reqId] = null;
            if (handledWants.Count > 200) handledWants.Clear();
        }
        void Answered(string a) { lock (handledWants) handledWants[reqId] = a; }
        var h = Find(mac);
        if (h == null || !h.Connected)
        {
            Answered("released");
            // Not ours. Answer anyway so the asker doesn't wait for us.
            net.Send(new JsonObject { ["type"] = "released", ["h"] = mac, ["id"] = reqId }, p);
            return;
        }
        bool byHand = force && !call && ((bool?)m["auto"] != true);
        // A call here comes first: only a tap on the other device takes the headphones away from it.
        if (InCall && !byHand)
        {
            Log.Write($"{p.Name} wants {h.Name} but there's a call here");
            if ((bool?)m["connected"] != true) { Answered("busy"); net.Send(new JsonObject { ["type"] = "busy", ["h"] = mac, ["id"] = reqId }, p); }
            return;
        }
        if ((bool?)m["connected"] == true)
        {
            // Multipoint: they have it too. Pause here so the headphones switch to them.
            await Media.PauseAll();
            suppressUntil = DateTime.UtcNow.AddSeconds(10);
            return;
        }
        // Only a phone call keeps them from an automatic switch (Windows can't tell; Android answers busy).
        if (PlayingHere && !force && !call)
        {
            Log.Write($"{p.Name} wants {h.Name} but it's playing here");
            Answered("busy");
            net.Send(new JsonObject { ["type"] = "busy", ["h"] = mac, ["id"] = reqId }, p);
            Notify?.Invoke($"{p.Name} wants {h.Name}", "Click to give them away.", () => _ = GiveTo(mac));
            return;
        }
        Log.Write($"releasing {h.Name} to {p.Name}{(call ? " (call)" : "")}");
        SetStatus($"Moving {h.Name} to {p.Name}…");
        await DisconnectLocal(mac);
        Answered("released");
        net.Send(new JsonObject { ["type"] = "released", ["h"] = mac, ["id"] = reqId }, p);
        lostAt = DateTime.UtcNow;
        Notify?.Invoke($"{h.Name} moved to {p.Name}", "Playback here was paused. Click to take them back.", () => _ = Request(force: true));
    }

    async Task GiveTo(string mac)
    {
        await DisconnectLocal(mac);
        // The other device is waiting for its "busy" answer to be overridden; tell everyone it's free.
        net.Broadcast(new JsonObject { ["type"] = "freed", ["h"] = mac });
    }

    public void Dispose() { timer.Dispose(); net.Dispose(); }
}
