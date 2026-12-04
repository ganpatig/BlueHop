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

    @Test fun macFormat() = assertEquals("407218BEC6BF", Proto.mac("40:72:18:be:c6:bf"))
}
