package dev.bluehop

import java.security.MessageDigest
import javax.crypto.Mac
import javax.crypto.spec.SecretKeySpec

/**
 * BlueHop wire protocol, identical to the Windows app: UDP port 47810,
 * "BH1 " + hex(HMAC-SHA256(key, json)) + " " + json, key = SHA-256("bluehop-v1:" + normalized pair code).
 */
object Proto {
    const val PORT = 47810

    fun normalize(code: String) = code.uppercase().filter { it.isLetterOrDigit() }

    fun keyFor(code: String): ByteArray =
        MessageDigest.getInstance("SHA-256").digest(("bluehop-v1:" + normalize(code)).toByteArray())

    private fun hmac(key: ByteArray, data: String): ByteArray =
        Mac.getInstance("HmacSHA256").run { init(SecretKeySpec(key, "HmacSHA256")); doFinal(data.toByteArray()) }

    fun encode(key: ByteArray, json: String): String =
        "BH1 " + hmac(key, json).joinToString("") { "%02x".format(it) } + " " + json

    fun decode(key: ByteArray, packet: String): String? {
        if (!packet.startsWith("BH1 ") || packet.length < 70) return null
        val macHex = packet.substring(4, 68)
        val json = packet.substring(69)
        val got = runCatching { ByteArray(32) { macHex.substring(it * 2, it * 2 + 2).toInt(16).toByte() } }.getOrNull() ?: return null
        return if (MessageDigest.isEqual(hmac(key, json), got)) json else null
    }

    /** "40:72:18:BE:C6:BF" -> "407218BEC6BF" (the form Windows uses). */
    fun mac(address: String) = address.replace(":", "").uppercase()

    private const val ALPHABET = "ABCDEFGHJKLMNPQRSTUVWXYZ23456789"
    fun newCode(): String {
        val r = java.security.SecureRandom()
        val c = CharArray(8) { ALPHABET[r.nextInt(ALPHABET.length)] }
        return String(c, 0, 4) + "-" + String(c, 4, 4)
    }
}
