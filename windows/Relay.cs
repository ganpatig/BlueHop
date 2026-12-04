using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;

namespace BlueHop;

/// <summary>
/// Internet path: devices that can't see each other on the network meet on an ntfy topic (https://ntfy.sh by
/// default; any ntfy server works). The topic name and the encryption key both come from the pair code:
///   topic = "bluehop_" + hex(SHA-256("bluehop-topic:" + code))[0..24]
///   body  = "BHE1 " + base64(nonce[12] + AES-256-GCM(SHA-256("bluehop-enc:" + code), packet) + tag[16])
/// so the relay only ever sees ciphertext. Messages are sent with "Cache: no" (not stored on the server).
/// </summary>
public sealed class Relay : IDisposable
{
    readonly Action<string> deliver;
    readonly HttpClient http = new() { Timeout = Timeout.InfiniteTimeSpan };
    CancellationTokenSource? cts;
    string? server, topic;
    byte[] encKey = new byte[32];
    // The free ntfy.sh server allows a burst of 60 requests, then 1 per 5 s, per IP address.
    double tokens = 20;
    DateTime tokensAt = DateTime.UtcNow;
    readonly object gate = new();

    public string State { get; private set; } = "Off";
    public event Action? StateChanged;

    public Relay(Action<string> deliver)
    {
        this.deliver = deliver;
        http.DefaultRequestHeaders.UserAgent.ParseAdd("BlueHop/1");
    }

    public static string TopicFor(string code) =>
        "bluehop_" + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes("bluehop-topic:" + Net.NormalizeCode(code)))).ToLowerInvariant()[..24];

    public static byte[] EncKeyFor(string code) =>
        SHA256.HashData(Encoding.UTF8.GetBytes("bluehop-enc:" + Net.NormalizeCode(code)));

    public static string Encrypt(byte[] key, string packet, byte[]? nonce = null)
    {
        nonce ??= RandomNumberGenerator.GetBytes(12);
        var plain = Encoding.UTF8.GetBytes(packet);
        var ct = new byte[plain.Length];
        var tag = new byte[16];
        using (var g = new AesGcm(key, 16)) g.Encrypt(nonce, plain, ct, tag);
        return "BHE1 " + Convert.ToBase64String([.. nonce, .. ct, .. tag]);
    }

    public static string? Decrypt(byte[] key, string body)
    {
        if (!body.StartsWith("BHE1 ")) return null;
        try
        {
            var all = Convert.FromBase64String(body[5..]);
            if (all.Length < 29) return null;
            var plain = new byte[all.Length - 28];
            using var g = new AesGcm(key, 16);
            g.Decrypt(all.AsSpan(0, 12), all.AsSpan(12, plain.Length), all.AsSpan(12 + plain.Length, 16), plain);
            return Encoding.UTF8.GetString(plain);
        }
        catch { return null; }
    }

    /// <summary>server null = internet path off.</summary>
    public void Configure(string? serverUrl, string code)
    {
        cts?.Cancel();
        server = serverUrl?.TrimEnd('/');
        topic = TopicFor(code);
        encKey = EncKeyFor(code);
        if (server == null) { SetState("Off"); return; }
        cts = new CancellationTokenSource();
        var ct = cts.Token;
        _ = Task.Run(() => Listen(ct));
    }

    void SetState(string st) { if (st != State) { State = st; Log.Write("internet relay: " + st); StateChanged?.Invoke(); } }

    async Task Listen(CancellationToken ct)
    {
        int backoff = 2;
        while (!ct.IsCancellationRequested)
        {
            try
            {
                SetState("Connecting");
                using var resp = await http.GetAsync($"{server}/{topic}/json", HttpCompletionOption.ResponseHeadersRead, ct);
                resp.EnsureSuccessStatusCode();
                using var reader = new StreamReader(await resp.Content.ReadAsStreamAsync(ct));
                SetState("Online");
                backoff = 2;
                while (!ct.IsCancellationRequested)
                {
                    // ntfy sends a keepalive every 45 s; silence for 100 s means the connection is dead.
                    var read = reader.ReadLineAsync(ct).AsTask();
                    if (await Task.WhenAny(read, Task.Delay(100_000, ct)) != read) break;
                    var line = await read;
                    if (line == null) break;
                    if (JsonNode.Parse(line) is not JsonObject ev || (string?)ev["event"] != "message") continue;
                    if (Decrypt(encKey, (string?)ev["message"] ?? "") is { } packet) deliver(packet);
                }
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { return; }
            catch (Exception e) { Log.Write("relay: " + e.Message); }
            if (ct.IsCancellationRequested) return;
            SetState("Offline");
            try { await Task.Delay(TimeSpan.FromSeconds(backoff), ct); } catch { return; }
            backoff = Math.Min(backoff * 2, 60);
        }
    }

    bool Take()
    {
        lock (gate)
        {
            var now = DateTime.UtcNow;
            tokens = Math.Min(20, tokens + (now - tokensAt).TotalSeconds / 5);
            tokensAt = now;
            if (tokens < 1) return false;
            tokens--;
            return true;
        }
    }

    /// <summary>Room for a non-essential message (keeps some allowance for handoffs).</summary>
    public bool HasSpare { get { lock (gate) return tokens > 6; } }

    /// <summary>False if it wasn't sent (relay off, not connected yet, or over the allowance).</summary>
    public bool Publish(string packet)
    {
        if (server == null || State != "Online" || !Take()) return false;
        var url = $"{server}/{topic}";
        var body = Encrypt(encKey, packet);
        _ = Task.Run(async () =>
        {
            try
            {
                using var req = new HttpRequestMessage(HttpMethod.Post, url) { Content = new StringContent(body) };
                req.Headers.Add("Cache", "no");
                req.Headers.Add("Firebase", "no");
                using var r = await http.SendAsync(req);
                if (!r.IsSuccessStatusCode) Log.Write($"relay publish: {(int)r.StatusCode}");
            }
            catch (Exception e) { Log.Write("relay publish: " + e.Message); }
        });
        return true;
    }

    public void Dispose() { cts?.Cancel(); http.Dispose(); }
}
