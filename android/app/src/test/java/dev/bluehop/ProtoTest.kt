package dev.bluehop

import org.junit.Assert.assertEquals
import org.junit.Assert.assertNull
import org.junit.Test

class ProtoTest {
    // Produced by the Windows app: BlueHop.exe --vector
    private val windowsPacket =
        "BH1 c6223dba23620e1f25f2544434d95acb8a6592d6801bd3eb4f8ae94d2fb7b6ed {\"type\":\"hello\"}"

    @Test fun matchesWindows() {
        assertEquals(windowsPacket, Proto.encode(Proto.keyFor("abcd-2345"), "{\"type\":\"hello\"}"))
        // Spaces, dashes and case in the pair code don't matter.
        assertEquals("{\"type\":\"hello\"}", Proto.decode(Proto.keyFor("ABCD 2345"), windowsPacket))
    }

    @Test fun rejectsWrongCode() {
        assertNull(Proto.decode(Proto.keyFor("ABCD-2346"), windowsPacket))
        assertNull(Proto.decode(Proto.keyFor("abcd-2345"), windowsPacket.replace("hello", "want")))
    }

    // Also from BlueHop.exe --vector: relay topic, relay encryption with an all-zero nonce, Bluetooth group tag + device hash.
    @Test fun relayMatchesWindows() {
        assertEquals("bluehop_8d6e2e026f7fab50ab7bb09b", Relay.topicFor("abcd-2345"))
        val body = "BHE1 AAAAAAAAAAAAAAAAWPCCmISqbgH72iGsnfi5Fmavsm4DuDth"
        assertEquals(body, Relay.encrypt(Relay.encKeyFor("abcd-2345"), "BH1 test", ByteArray(12)))
        assertEquals("BH1 test", Relay.decrypt(Relay.encKeyFor("ABCD 2345"), body))
        assertNull(Relay.decrypt(Relay.encKeyFor("ABCD-2346"), body))
    }

    @Test fun bluetoothMatchesWindows() {
        assertEquals("2C527934", BleLink.hex(BleLink.tagFor("abcd-2345")))
        assertEquals("FD6120DF", BleLink.hex(BleLink.hashOf("testpc000001")))
    }

    // From BlueHop.exe --beacon-vector.
    @Test fun beaconMatchesWindows() {
        val k = Proto.keyFor("abcd-2345"); val t = BleLink.tagFor("abcd-2345")
        val want = org.json.JSONObject().put("type", "want").put("to", "phone1").put("id", "beef").put("h", "407218BEC6BF").put("force", true).put("auto", true)
        val hello = org.json.JSONObject("{\"type\":\"hello\",\"playing\":true,\"call\":false,\"hs\":[{\"h\":\"74CA60245472\",\"c\":false},{\"h\":\"407218BEC6BF\",\"c\":true}]}")
        val bw = Beacon.encode(k, t, "pc1", 0x1234, want)!!
        assertEquals("2C5279343A4ACB76341231B3788A13EFBEEAEB4D9C87ADDB", BleLink.hex(bw))
        assertEquals("2C5279343A4ACB7601000001EAEB4D0000000000FF8F772B", BleLink.hex(Beacon.encode(k, t, "pc1", 1, hello)!!))
        val pc = BleLink.hex(BleLink.hashOf("pc1"))
        // Network flags (0.5.1): local network up, internet relay down.
        val bf = Beacon.encode(k, t, "pc1", 2, JSONObjectCopy(hello).put("lan", true).put("net", false))!!
        assertEquals("2C5279343A4ACB7602000015EAEB4D000000000093164E57", BleLink.hex(bf))
        val fb = Beacon.decode(k, t, "phone1", bf, { if (it == pc) "pc1" else null }, emptyList())!!
        assertEquals(true, fb.getBoolean("lan")); assertEquals(false, fb.getBoolean("net"))
        assertEquals(false, Beacon.decode(k, t, "phone1", Beacon.encode(k, t, "pc1", 1, hello)!!, { "pc1" }, emptyList())!!.has("net"))
        val back = Beacon.decode(k, t, "phone1", bw, { if (it == pc) "pc1" else null }, listOf("407218BEC6BF"))!!
        assertEquals("want", back.getString("type")); assertEquals("pc1", back.getString("from"))
        assertEquals("phone1", back.getString("to")); assertEquals("beef", back.getString("id"))
        assertEquals("407218BEC6BF", back.getString("h")); assertEquals(true, back.getBoolean("auto"))
        // Tampered or wrong pair code: rejected.
        assertNull(Beacon.decode(k, t, "phone1", bw.copyOf().also { it[11] = 0 }, { "pc1" }, emptyList()))
        assertNull(Beacon.decode(Proto.keyFor("abcd-2346"), t, "phone1", bw, { "pc1" }, emptyList()))
    }

    private fun JSONObjectCopy(o: org.json.JSONObject) = org.json.JSONObject(o.toString())

    @Test fun macFormat() = assertEquals("407218BEC6BF", Proto.mac("40:72:18:be:c6:bf"))
}
