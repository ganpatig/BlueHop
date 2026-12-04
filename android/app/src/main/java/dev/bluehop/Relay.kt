package dev.bluehop

import android.os.SystemClock
import android.util.Base64
import android.util.Log
import org.json.JSONObject
import java.net.HttpURLConnection
import java.net.URL
import java.security.MessageDigest
import java.security.SecureRandom
import java.util.concurrent.Executors
import javax.crypto.Cipher
import javax.crypto.spec.GCMParameterSpec
import javax.crypto.spec.SecretKeySpec

/**
 * Internet path, identical to the Windows app: an ntfy topic named from the pair code, every message AES-256-GCM
 * encrypted with a key from the pair code ("BHE1 " + base64(nonce + ciphertext + tag)), sent with "Cache: no".
 */
class Relay(private val deliver: (String) -> Unit, private val onState: () -> Unit) {
    @Volatile var state = "Off"; private set
    @Volatile private var server: String? = null
    @Volatile private var topic = ""
    @Volatile private var encKey = ByteArray(32)
    @Volatile private var generation = 0
    private val sender = Executors.newSingleThreadExecutor()
    private var tokens = 20.0
    private var tokensAt = SystemClock.elapsedRealtime()

    private fun setState(s: String) { if (s != state) { state = s; Log.i(TAG, "internet relay: $s"); onState() } }

    fun configure(serverUrl: String?, code: String) {
        generation++
        server = serverUrl?.trimEnd('/')
        topic = topicFor(code)
        encKey = encKeyFor(code)
        if (server == null) { setState("Off"); return }
        val gen = generation
        Thread({ listen(gen) }, "bluehop-relay").start()
    }

    fun stop() { generation++; setState("Off") }

    private fun listen(gen: Int) {
        var backoff = 2L
        while (gen == generation) {
            var conn: HttpURLConnection? = null
            try {
                setState("Connecting")
                conn = (URL("$server/$topic/json").openConnection() as HttpURLConnection).apply {
                    connectTimeout = 15_000
                    readTimeout = 100_000 // ntfy keepalive is every 45 s
                    setRequestProperty("User-Agent", "BlueHop/1")
                }
                val reader = conn.inputStream.bufferedReader()
                setState("Online")
                backoff = 2
                while (gen == generation) {
                    val line = reader.readLine() ?: break
                    val ev = runCatching { JSONObject(line) }.getOrNull() ?: continue
                    if (ev.optString("event") != "message") continue
                    decrypt(encKey, ev.optString("message"))?.let(deliver)
                }
            } catch (e: Exception) {
                if (gen == generation) Log.i(TAG, "relay: $e")
            } finally {
                runCatching { conn?.disconnect() }
            }
            if (gen != generation) return
            setState("Offline")
            Thread.sleep(backoff * 1000)
            backoff = minOf(backoff * 2, 60)
        }
    }

    @Synchronized private fun take(): Boolean {
        val now = SystemClock.elapsedRealtime()
        tokens = minOf(20.0, tokens + (now - tokensAt) / 5000.0)
        tokensAt = now
        if (tokens < 1) return false
        tokens -= 1
        return true
    }

    val hasSpare @Synchronized get() = tokens > 6

    /** False if it wasn't sent (relay off, not connected yet, or over the allowance). */
    fun publish(packet: String): Boolean {
        val s = server ?: return false
        if (state != "Online" || !take()) return false
        val url = "$s/$topic"
        val body = encrypt(encKey, packet)
        sender.execute {
            runCatching {
                val c = (URL(url).openConnection() as HttpURLConnection).apply {
                    requestMethod = "POST"; doOutput = true; connectTimeout = 10_000; readTimeout = 10_000
                    setRequestProperty("Cache", "no"); setRequestProperty("Firebase", "no"); setRequestProperty("User-Agent", "BlueHop/1")
                }
                c.outputStream.use { it.write(body.toByteArray()) }
                if (c.responseCode !in 200..299) Log.i(TAG, "relay publish: ${c.responseCode}")
                c.disconnect()
            }.onFailure { Log.i(TAG, "relay publish: $it") }
        }
        return true
    }

    companion object {
        const val TAG = "BlueHop"
        private fun sha(s: String) = MessageDigest.getInstance("SHA-256").digest(s.toByteArray())

        fun topicFor(code: String) = "bluehop_" + sha("bluehop-topic:" + Proto.normalize(code)).joinToString("") { "%02x".format(it) }.take(24)
        fun encKeyFor(code: String): ByteArray = sha("bluehop-enc:" + Proto.normalize(code))

        fun encrypt(key: ByteArray, packet: String, nonce: ByteArray = ByteArray(12).also { SecureRandom().nextBytes(it) }): String {
            val c = Cipher.getInstance("AES/GCM/NoPadding")
            c.init(Cipher.ENCRYPT_MODE, SecretKeySpec(key, "AES"), GCMParameterSpec(128, nonce))
            return "BHE1 " + b64enc(nonce + c.doFinal(packet.toByteArray()))
        }

        fun decrypt(key: ByteArray, body: String): String? {
            if (!body.startsWith("BHE1 ")) return null
            return runCatching {
                val all = b64dec(body.substring(5))
                val c = Cipher.getInstance("AES/GCM/NoPadding")
                c.init(Cipher.DECRYPT_MODE, SecretKeySpec(key, "AES"), GCMParameterSpec(128, all, 0, 12))
                String(c.doFinal(all, 12, all.size - 12))
            }.getOrNull()
        }

        // java.util.Base64 is API 26+, same as minSdk; it also works in plain JVM unit tests (android.util.Base64 doesn't).
        private fun b64enc(b: ByteArray) = java.util.Base64.getEncoder().encodeToString(b)
        private fun b64dec(s: String) = java.util.Base64.getDecoder().decode(s)
    }
}
