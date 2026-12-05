using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;

namespace BlueHop;

/// <summary>
/// Bluetooth beacons: BlueHop messages squeezed into a plain BLE advertisement, the way Apple devices share "who's
/// playing" (no connection to set up, so nothing to fail; every nearby device just hears it). Identical on Android.
///
/// Manufacturer data, company 0xFFFF, 24 bytes:
///   [0..4)   group tag   HMAC(pair key, "bluehop-ble")[0..4]
///   [4..8)   sender      SHA-256(device id)[0..4]
///   [8..10)  seq         u16 LE, new for every new beacon
///   [10]     kind        low nibble: 0 state, 1 want, 2 released, 3 busy, 4 freed;
///                        flags 0x10 force, 0x20 auto, 0x40 call, 0x80 connected (multipoint want)
///   [11..20) body        state: [11] bit0 playing, bit1 on a call, bit2 has a local network, bit3 internet relay
///                               online, bit4 bits 2-3 present; [12..15) headphones connected here (mac hash)
///                        else:  [11..15) target (SHA-256(id)[0..4], zero = everyone); [15..17) request id u16 LE;
///                               [17..20) headphones (mac hash)
///   [20..24) signature   HMAC(pair key, "bluehop-beacon" + bytes [0..20))[0..4]
/// mac hash = SHA-256("bluehop-mac:" + MAC in upper case)[0..3]. Request ids are 4 hex digits so they fit.
/// </summary>
public static class Beacon
{
    public const ushort Company = 0xFFFF;
    public const int Size = 24;
    static readonly string[] Types = ["hello", "want", "released", "busy", "freed"];

    public static byte[] MacHash(string mac) => SHA256.HashData(Encoding.UTF8.GetBytes("bluehop-mac:" + mac.ToUpperInvariant()))[..3];

    static byte[] Sign(byte[] key, ReadOnlySpan<byte> first20) =>
        HMACSHA256.HashData(key, (byte[])[.. Encoding.UTF8.GetBytes("bluehop-beacon"), .. first20])[..4];

    public static string NewRequestId() => RandomNumberGenerator.GetInt32(1, 0x10000).ToString("x4");

    /// <summary>The beacon for a message, or null if the message has no beacon form.</summary>
    public static byte[]? Encode(byte[] key, byte[] tag, string selfId, ushort seq, JsonObject m)
    {
        int type = Array.IndexOf(Types, (string?)m["type"]);
        if (type < 0) return null;
        var b = new byte[Size];
        tag.CopyTo(b, 0);
        Ble.HashOf(selfId).CopyTo(b, 4);
        b[8] = (byte)seq; b[9] = (byte)(seq >> 8);
        int kind = type;
        if ((bool?)m["force"] == true) kind |= 0x10;
        if ((bool?)m["auto"] == true) kind |= 0x20;
        if ((bool?)m["call"] == true) kind |= 0x40;
        if ((bool?)m["connected"] == true) kind |= 0x80;
        b[10] = (byte)kind;
        if (type == 0)
        {
            b[11] = (byte)(((bool?)m["playing"] == true ? 1 : 0) | ((bool?)m["call"] == true ? 2 : 0));
            // Which backup paths this device has right now (bit 4 says the bits are there; 0.5.0 didn't send them).
            if (m["lan"] != null || m["net"] != null)
                b[11] |= (byte)(0x10 | ((bool?)m["lan"] == true ? 4 : 0) | ((bool?)m["net"] == true ? 8 : 0));
            b[10] = 0;
            if (m["hs"] is JsonArray hs && hs.OfType<JsonObject>().FirstOrDefault(h => (bool?)h["c"] == true) is { } c)
                MacHash((string?)c["h"] ?? "").CopyTo(b, 12);
        }
        else
        {
            if ((string?)m["to"] is { } to) Ble.HashOf(to).CopyTo(b, 11);
            if (ushort.TryParse((string?)m["id"], System.Globalization.NumberStyles.HexNumber, null, out var id) && ((string?)m["id"])?.Length == 4)
            { b[15] = (byte)id; b[16] = (byte)(id >> 8); }
            if ((string?)m["h"] is { Length: > 0 } h) MacHash(h).CopyTo(b, 17);
        }
        Sign(key, b.AsSpan(0, 20)).CopyTo(b, 20);
        return b;
    }

    /// <summary>
    /// A beacon back to a message (from = the sender's id). Null if it isn't ours, isn't signed with our pair key, is
    /// our own, or comes from a device we don't know yet (it has to say hello over another path once).
    /// </summary>
    public static JsonObject? Decode(byte[] key, byte[] tag, string selfId, byte[] b, Func<string, string?> idOfHash, IEnumerable<string> localMacs)
    {
        if (b.Length != Size || !b.AsSpan(0, 4).SequenceEqual(tag)) return null;
        if (!CryptographicOperations.FixedTimeEquals(Sign(key, b.AsSpan(0, 20)), b.AsSpan(20, 4))) return null;
        var dev = Convert.ToHexString(b, 4, 4);
        if (dev == Convert.ToHexString(Ble.HashOf(selfId))) return null;
        var from = idOfHash(dev);
        if (from == null) return null;
        int seq = b[8] | (b[9] << 8), kind = b[10], type = kind & 0x0F;
        if (type >= Types.Length) return null;
        string? MacOf(int at)
        {
            if (b.AsSpan(at, 3).SequenceEqual(new byte[3])) return null;
            return localMacs.FirstOrDefault(mac => MacHash(mac).AsSpan().SequenceEqual(b.AsSpan(at, 3)));
        }
        var m = new JsonObject
        {
            ["type"] = Types[type], ["from"] = from, ["v"] = 1,
            // Negative, so it never collides with the seq of a packet that came by another path.
            ["seq"] = -1L - seq, ["ts"] = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(), ["beacon"] = true,
        };
        if (type == 0)
        {
            m["partial"] = true;
            m["playing"] = (b[11] & 1) != 0;
            m["call"] = (b[11] & 2) != 0;
            if ((b[11] & 0x10) != 0) { m["lan"] = (b[11] & 4) != 0; m["net"] = (b[11] & 8) != 0; }
            m["hc"] = MacOf(12);
        }
        else
        {
            if (!b.AsSpan(11, 4).SequenceEqual(new byte[4]))
                m["to"] = b.AsSpan(11, 4).SequenceEqual(Ble.HashOf(selfId)) ? selfId : "someone else";
            m["id"] = (b[15] | (b[16] << 8)).ToString("x4");
            m["h"] = MacOf(17) ?? "";
            m["force"] = (kind & 0x10) != 0;
            m["auto"] = (kind & 0x20) != 0;
            m["call"] = (kind & 0x40) != 0;
            if ((kind & 0x80) != 0) m["connected"] = true;
        }
        return m;
    }
}
