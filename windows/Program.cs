namespace BlueHop;

static class Program
{
    [STAThread]
    static int Main(string[] args)
    {
        if (args.Length > 0 && args[0].StartsWith("--") && args[0] != "--tray")
            return Cli.Run(args);
        var show = new EventWaitHandle(false, EventResetMode.AutoReset, @"Local\BlueHop.Show", out bool first);
        if (!first) { show.Set(); return 0; }   // already running: ask it to open its window
        Log.Write("BlueHop starting");
        var app = new App();
        app.InitializeComponent();
        app.Startup += (_, _) => app.Start(firstRunUi: args.Length == 0, show, openFlyout: args.Contains("--flyout"));
        app.Run();
        return 0;
    }
}

static class Cli
{
    [System.Runtime.InteropServices.DllImport("kernel32.dll")] static extern bool AttachConsole(int pid);

    public static int Run(string[] a)
    {
        AttachConsole(-1);
        Log.Console = true;
        var list = BtAudio.List();
        switch (a[0])
        {
            case "--list":
                foreach (var h in list) Console.WriteLine($"{h.Mac}  {(h.Connected ? "connected   " : "disconnected")}  {h.Name}  ({h.FilterIds.Count} filters)");
                Console.WriteLine($"peak={BtAudio.DefaultOutputPeak():0.000}");
                return 0;
            case "--connect" or "--disconnect":
                var hs = list.FirstOrDefault(x => x.Mac.Equals(a[1], StringComparison.OrdinalIgnoreCase) || x.Name.Contains(a[1], StringComparison.OrdinalIgnoreCase));
                if (hs == null) { Console.WriteLine("not found"); return 1; }
                var sw = System.Diagnostics.Stopwatch.StartNew();
                var ok = (a[0] == "--connect" ? BtAudio.ConnectAsync(hs.Mac, true) : BtAudio.DisconnectAsync(hs.Mac)).Result;
                Console.WriteLine($"{(ok ? "done" : "failed")} in {sw.Elapsed.TotalSeconds:0.0} s");
                return ok ? 0 : 1;
            case "--ks":
                BtAudio.Raw(list.First(x => x.Mac == a[1].ToUpperInvariant()), uint.Parse(a[2]), uint.Parse(a[3]));
                return 0;
            case "--svc":
                foreach (var (g, e) in BtService.Set(a[1], a[2] == "1", BtService.A2dpSink))
                    Console.WriteLine($"{g} -> {e}");
                return 0;
            case "--ksfilters":
                {
                    var infos = Windows.Devices.Enumeration.DeviceInformation.FindAllAsync(
                        "System.Devices.InterfaceClassGuid:=\"{6994AD04-93EF-11D0-A3CC-00A0C9223196}\"").AsTask().Result;
                    foreach (var di in infos)
                        if (di.Id.Contains("intcbt", StringComparison.OrdinalIgnoreCase) || di.Id.Contains("bthenum", StringComparison.OrdinalIgnoreCase))
                            Console.WriteLine($"{di.IsEnabled} {di.Name} | {di.Id}");
                    return 0;
                }
            case "--endpoints":
                foreach (var l in BtAudio.DescribeEndpoints()) Console.WriteLine(l);
                return 0;
            case "--relay-sim":
                return RelaySim(a.Length > 1 ? a[1] : "TEST-2345", a.Length > 2 ? a[2] : null);
            case "--vector":
                Console.WriteLine(Net.Encode(Net.KeyFor("abcd-2345"), "{\"type\":\"hello\"}"));
                Console.WriteLine(Relay.TopicFor("abcd-2345"));
                Console.WriteLine(Relay.Encrypt(Relay.EncKeyFor("abcd-2345"), "BH1 test", new byte[12]));
                Console.WriteLine(Convert.ToHexString(Ble.TagFor("abcd-2345")) + " " + Convert.ToHexString(Ble.HashOf("testpc000001")));
                return 0;
        }
        return 2;
    }

    /// <summary>Test helper: a fake phone that is only reachable through the internet relay and always lets go.</summary>
    /// <summary>A fake Android phone on the internet relay. With <paramref name="take"/> (a MAC) it plays sound and
    /// asks for those headphones the way an automatic switch does.</summary>
    static int RelaySim(string code, string? take = null)
    {
        if (code == "settings") code = Settings.Load().Code;
        var key = Net.KeyFor(code);
        long seq = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        Relay? relay = null;
        string Pack(System.Text.Json.Nodes.JsonObject m)
        {
            m["v"] = 1; m["from"] = "relaysim0001"; m["seq"] = ++seq; m["ts"] = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            return Net.Encode(key, m.ToJsonString());
        }
        relay = new Relay(p =>
        {
            var json = Net.Decode(key, p);
            if (json == null || System.Text.Json.Nodes.JsonNode.Parse(json) is not System.Text.Json.Nodes.JsonObject m || (string?)m["from"] == "relaysim0001") return;
            Console.WriteLine($"{DateTime.Now:HH:mm:ss} relay RX {(string?)m["type"]} from {(string?)m["name"] ?? (string?)m["from"]} to={(string?)m["to"]}");
            if ((string?)m["type"] is "released" or "busy") Console.WriteLine($"  reply: {(string?)m["type"]}");
            if ((string?)m["type"] == "want")
            {
                relay!.Publish(Pack(new() { ["type"] = "released", ["h"] = (string?)m["h"], ["id"] = (string?)m["id"], ["to"] = (string?)m["from"] }));
                Console.WriteLine("  -> released");
            }
        });
        relay.StateChanged += () => Console.WriteLine($"{DateTime.Now:HH:mm:ss} relay {relay.State}");
        relay.Configure("https://ntfy.sh", code);
        for (int i = 0; i < 6; i++)
        {
            Thread.Sleep(i == 0 ? 3000 : 10000);
            if (take != null && i == 1)
            {
                relay.Publish(Pack(new() { ["type"] = "want", ["h"] = take.ToUpperInvariant(), ["force"] = true, ["auto"] = true, ["id"] = "simtake" }));
                Console.WriteLine($"{DateTime.Now:HH:mm:ss} sent auto want for {take}");
            }
            relay.Publish(Pack(new() { ["type"] = "hello", ["name"] = "Relay Pixel", ["plat"] = "android", ["playing"] = false,
                ["hs"] = new System.Text.Json.Nodes.JsonArray(new System.Text.Json.Nodes.JsonObject { ["h"] = "407218BEC6BF", ["n"] = "OnePlus Buds Pro 3", ["c"] = true }) }));
        }
        return 0;
    }
}
