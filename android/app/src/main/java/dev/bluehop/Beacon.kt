package dev.bluehop

import org.json.JSONObject
import java.security.MessageDigest
import java.security.SecureRandom
import javax.crypto.Mac
import javax.crypto.spec.SecretKeySpec

/**
 * Bluetooth beacons: BlueHop messages squeezed into a plain BLE advertisement, the way Apple devices share "who's
 * playing" (no connection to set up, so nothing to fail). Byte for byte the same as Beacon.cs on Windows:
 *
 * Manufacturer data, company 0xFFFF, 24 bytes:
 *   [0..4)   group tag   HMAC(pair key, "bluehop-ble")[0..4]
 *   [4..8)   sender      SHA-256(device id)[0..4]
 *   [8..10)  seq         u16 LE
 *   [10]     kind        low nibble: 0 state, 1 want, 2 released, 3 busy, 4 freed;
 *                        flags 0x10 force, 0x20 auto, 0x40 call, 0x80 connected
 *   [11..20) body        state: [11] bit0 playing, bit1 on a call, bit2 has a local network, bit3 internet relay
 *                               online, bit4 bits 2-3 present; [12..15) headphones connected here (mac hash)
 *                        else:  [11..15) target hash (zero = everyone); [15..17) request id u16 LE; [17..20) mac hash
 *   [20..24) signature   HMAC(pair key, "bluehop-beacon" + bytes [0..20))[0..4]
 */
object Beacon {
    const val COMPANY = 0xFFFF
    const val SIZE = 24
    private val TYPES = listOf("hello", "want", "released", "busy", "freed")
    private val rnd = SecureRandom()

    fun macHash(mac: String): ByteArray = MessageDigest.getInstance("SHA-256").digest(("bluehop-mac:" + mac.uppercase()).toByteArray()).copyOf(3)

    private fun sign(key: ByteArray, b: ByteArray): ByteArray =
        Mac.getInstance("HmacSHA256").run { init(SecretKeySpec(key, "HmacSHA256")); update("bluehop-beacon".toByteArray()); doFinal(b.copyOf(20)) }.copyOf(4)

    fun newRequestId(): String = "%04x".format(1 + rnd.nextInt(0xFFFF))

    fun encode(key: ByteArray, tag: ByteArray, selfId: String, seq: Int, m: JSONObject): ByteArray? {
        val type = TYPES.indexOf(m.optString("type"))
        if (type < 0) return null
        val b = ByteArray(SIZE)
        tag.copyInto(b, 0)
        BleLink.hashOf(selfId).copyInto(b, 4)
        b[8] = seq.toByte(); b[9] = (seq shr 8).toByte()
        if (type == 0) {
            b[10] = 0
            var st = (if (m.optBoolean("playing")) 1 else 0) or (if (m.optBoolean("call")) 2 else 0)
            // Which backup paths this device has right now (bit 4 says the bits are there; 0.5.0 didn't send them).
            if (m.has("lan") || m.has("net")) st = st or 0x10 or (if (m.optBoolean("lan")) 4 else 0) or (if (m.optBoolean("net")) 8 else 0)
            b[11] = st.toByte()
            val hs = m.optJSONArray("hs")
            if (hs != null) for (i in 0 until hs.length()) {
                val o = hs.getJSONObject(i)
                if (o.optBoolean("c")) { macHash(o.optString("h")).copyInto(b, 12); break }
            }
        } else {
            var kind = type
            if (m.optBoolean("force")) kind = kind or 0x10
            if (m.optBoolean("auto")) kind = kind or 0x20
            if (m.optBoolean("call")) kind = kind or 0x40
            if (m.optBoolean("connected")) kind = kind or 0x80
            b[10] = kind.toByte()
            if (m.has("to")) BleLink.hashOf(m.getString("to")).copyInto(b, 11)
            val id = m.optString("id")
            if (id.length == 4) id.toIntOrNull(16)?.let { b[15] = it.toByte(); b[16] = (it shr 8).toByte() }
            val h = m.optString("h")
            if (h.isNotEmpty()) macHash(h).copyInto(b, 17)
        }
        sign(key, b).copyInto(b, 20)
        return b
    }

    /** Back to a message; null if not ours, not signed with our key, our own, or from a device we don't know yet. */
    fun decode(key: ByteArray, tag: ByteArray, selfId: String, b: ByteArray, idOfHash: (String) -> String?, localMacs: List<String>): JSONObject? {
        if (b.size != SIZE || !b.copyOfRange(0, 4).contentEquals(tag)) return null
        if (!MessageDigest.isEqual(sign(key, b), b.copyOfRange(20, 24))) return null
        val dev = BleLink.hex(b.copyOfRange(4, 8))
        if (dev == BleLink.hex(BleLink.hashOf(selfId))) return null
        val from = idOfHash(dev) ?: return null
        val seq = (b[8].toInt() and 0xFF) or ((b[9].toInt() and 0xFF) shl 8)
        val kind = b[10].toInt() and 0xFF
        val type = kind and 0x0F
        if (type >= TYPES.size) return null
        fun macOf(at: Int): String? {
            val hh = b.copyOfRange(at, at + 3)
            if (hh.all { it.toInt() == 0 }) return null
            return localMacs.firstOrNull { macHash(it).contentEquals(hh) }
        }
        val m = JSONObject().put("type", TYPES[type]).put("from", from).put("v", 1)
            .put("seq", -1L - seq).put("ts", System.currentTimeMillis()).put("beacon", true)
        if (type == 0) {
            val st = b[11].toInt()
            m.put("partial", true).put("playing", (st and 1) != 0).put("call", (st and 2) != 0)
            if ((st and 0x10) != 0) m.put("lan", (st and 4) != 0).put("net", (st and 8) != 0)
            macOf(12)?.let { m.put("hc", it) }
        } else {
            val target = b.copyOfRange(11, 15)
            if (!target.all { it.toInt() == 0 }) m.put("to", if (target.contentEquals(BleLink.hashOf(selfId))) selfId else "someone else")
            m.put("id", "%04x".format((b[15].toInt() and 0xFF) or ((b[16].toInt() and 0xFF) shl 8)))
            m.put("h", macOf(17) ?: "")
            m.put("force", (kind and 0x10) != 0).put("auto", (kind and 0x20) != 0).put("call", (kind and 0x40) != 0)
            if ((kind and 0x80) != 0) m.put("connected", true)
        }
        return m
    }
}
