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
    @Volatile private var conn: HttpURLConnection? = null
    // The relay sends our own messages back to us: one that doesn't come back means the connection is dead
    // (network gone, phone woke up...), long before ntfy's 45 s keepalive would tell.
    private val echoLock = Any()
    private var awaitingEcho: String? = null
    private val checker = Executors.newSingleThreadScheduledExecutor()
    // The free ntfy.sh server also allows only 250 messages a day per internet address. Keep 50 for handoffs; the
    // server's own "come back later" (429 + Retry-After) stops everything until then.
    private val sentDay = ArrayDeque<Long>()
    @Volatile var blockedUntil = 0L; private set

    private fun setState(s: String) { if (s != state) { state = s; Log.i(TAG, "internet relay: $s"); onState() } }

    fun configure(serverUrl: String?, code: String) {
        generation++
        server = serverUrl?.trimEnd('/')
        topic = topicFor(code)
        encKey = encKeyFor(code)
        if (server == null) { runCatching { conn?.disconnect() }; setState("Off"); return }
        start()
    }

    private fun start() {
        synchronized(echoLock) { awaitingEcho = null }
        val gen = ++generation
        runCatching { conn?.disconnect() }
        Thread({ listen(gen) }, "bluehop-relay").start()
    }

    /** The network changed: reconnect now if we're not connected (skips the retry wait). */
    fun networkChanged() { if (server != null && state != "Online") start() }

    fun stop() { generation++; runCatching { conn?.disconnect() }; setState("Off") }

    private fun listen(gen: Int) {
        var backoff = 2L
        while (gen == generation) {
            var conn: HttpURLConnection? = null
            try {
                setState("Connecting")
                conn = (URL("$server/$topic/json").openConnection() as HttpURLConnection).also { this.conn = it }.apply {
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
                    val msg = ev.optString("message")
                    synchronized(echoLock) { if (awaitingEcho == msg) awaitingEcho = null }
                    decrypt(encKey, msg)?.let(deliver)
                }
            } catch (e: Exception) {
                if (gen == generation) Log.i(TAG, "relay: $e")
            } finally {
                runCatching { conn?.disconnect() }
            }
            if (gen != generation) return
            setState("Offline")
            Thread.sleep(backoff * 1000)
            backoff = minOf(backoff * 2, 20)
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

    /** False if it wasn't sent (relay off, not connected, over the allowance). Essential = a handoff (may use the reserve). */
    fun publish(packet: String, essential: Boolean = false): Boolean {
        val s = server ?: return false
        val now = SystemClock.elapsedRealtime()
        if (state != "Online" || now < blockedUntil) return false
        synchronized(sentDay) {
            while (sentDay.isNotEmpty() && now - sentDay.first() > 86_400_000L) sentDay.removeFirst()
            if (!essential && sentDay.size >= 200) return false
        }
        if (!take()) return false
        synchronized(sentDay) { sentDay.addLast(now) }
        val url = "$s/$topic"
        val body = encrypt(encKey, packet)
        val check = synchronized(echoLock) { (awaitingEcho == null).also { if (it) awaitingEcho = body } }
        fun forget() = synchronized(echoLock) { if (awaitingEcho == body) awaitingEcho = null }
        sender.execute {
            runCatching {
                val c = (URL(url).openConnection() as HttpURLConnection).apply {
                    requestMethod = "POST"; doOutput = true; connectTimeout = 20_000; readTimeout = 20_000
                    setRequestProperty("Cache", "no"); setRequestProperty("Firebase", "no"); setRequestProperty("User-Agent", "BlueHop/1")
                }
                c.outputStream.use { it.write(body.toByteArray()) }
                val ok = c.responseCode in 200..299
                c.disconnect()
                if (!ok) {
                    if (c.responseCode == 429) {
                        val wait = (c.getHeaderField("Retry-After")?.toLongOrNull() ?: 300L).coerceAtMost(86_400L)
                        blockedUntil = SystemClock.elapsedRealtime() + wait * 1000
                        Log.i(TAG, "relay: server limit reached, pausing ${wait / 60} min"); onState()
                    } else Log.i(TAG, "relay publish: ${c.responseCode}")
                    forget()
                }
                // The server took it: it reaches every listener (us included) within a second or two.
                else if (check) checker.schedule({
                    val dead = synchronized(echoLock) { (awaitingEcho == body).also { if (it) awaitingEcho = null } }
                    if (dead && server != null && state == "Online") { Log.i(TAG, "relay: own message didn't come back, reconnecting"); setState("Offline"); start() }
                }, 5, java.util.concurrent.TimeUnit.SECONDS)
            }.onFailure {
                // Sending failed (slow or no network): that alone doesn't say the listening connection is dead.
                Log.i(TAG, "relay publish: $it"); forget()
            }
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
