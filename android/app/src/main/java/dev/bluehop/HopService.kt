package dev.bluehop

import android.app.Notification
import android.app.NotificationChannel
import android.app.NotificationManager
import android.app.PendingIntent
import android.app.Service
import android.bluetooth.BluetoothAdapter
import android.content.BroadcastReceiver
import android.content.Context
import android.content.Intent
import android.content.IntentFilter
import android.content.SharedPreferences
import android.media.AudioManager
import android.net.ConnectivityManager
import android.net.Network
import android.net.NetworkCapabilities
import android.net.wifi.WifiManager
import android.os.Build
import android.os.IBinder
import android.os.SystemClock
import android.provider.Settings
import android.util.Log
import android.view.KeyEvent
import org.json.JSONArray
import org.json.JSONObject
import java.net.DatagramPacket
import java.net.DatagramSocket
import java.net.InetAddress
import java.net.InetSocketAddress
import java.net.NetworkInterface
import java.util.concurrent.ConcurrentHashMap
import java.util.concurrent.Executors
import java.util.concurrent.LinkedBlockingQueue
import java.util.concurrent.TimeUnit
import java.util.concurrent.atomic.AtomicBoolean
import java.util.concurrent.atomic.AtomicLong

enum class Via { WIFI, BLUETOOTH, INTERNET }

class Peer(val id: String) {
    @Volatile var name = ""
    @Volatile var plat = ""
    @Volatile var lan: InetAddress? = null
    @Volatile var headsets: Map<String, Pair<String, Boolean>> = emptyMap()
    @Volatile var playing = false
    @Volatile var call = false
    @Volatile var lastWifi = -1_000_000L
    @Volatile var lastBluetooth = -1_000_000L
    @Volatile var lastInternet = -1_000_000L
    /** How long a path counts as working after a hello: from the device's own hello interval ("li"/"ri"). */
    @Volatile var wifiWindow = 8_000L
    @Volatile var internetWindow = 75_000L
    fun has(mac: String) = headsets[mac]?.second == true

    /** Hellos come every 2 s on Wi-Fi, 5 s on Bluetooth and 30 s through the internet relay. */
    fun fresh(v: Via): Boolean {
        val now = SystemClock.elapsedRealtime()
        return when (v) {
            Via.WIFI -> now - lastWifi < wifiWindow
            Via.BLUETOOTH -> now - lastBluetooth < 16_000
            // Heard through the relay lately, or (nearby, so no relay messages needed) both of us are connected to it.
            Via.INTERNET -> now - lastInternet < internetWindow || (relayOnline && netUp && (fresh(Via.BLUETOOTH) || fresh(Via.WIFI)))
        }
    }
    val online get() = fresh(Via.WIFI) || fresh(Via.BLUETOOTH) || fresh(Via.INTERNET)
    /** The device says it's connected to the relay (its last hello or beacon). */
    @Volatile var netUp = false
    /** Paths switched off in BlueHop on that device (from its hello). */
    @Volatile var wifiOff = false
    @Volatile var internetOff = false
    @Volatile var bluetoothOff = false
    /** Neither Bluetooth nor Wi-Fi reaches it: messages have to go through the relay. */
    val needsRelay get() = !fresh(Via.BLUETOOTH) && !fresh(Via.WIFI)
    companion object { @Volatile var relayOnline = false }
    /**
     * The main path that reaches this device right now: Bluetooth first (like Apple devices: no network needed, and
     * only devices actually near each other), then Wi-Fi, then the internet relay. Messages still go on every path.
     */
    val best get() = if (fresh(Via.BLUETOOTH)) Via.BLUETOOTH else if (fresh(Via.WIFI)) Via.WIFI else Via.INTERNET
}

/**
 * Runs all the time (foreground service): talks to the other BlueHop devices on the Wi-Fi network and moves the
 * headphones to this phone when it starts playing, or hands them over when another device asks.
 */
class HopService : Service() {
    private lateinit var prefs: SharedPreferences
    private lateinit var bt: BtControl
    private lateinit var audio: AudioManager
    private var socket: DatagramSocket? = null
    /** The Wi-Fi / local network path; off = nothing is sent or taken from the LAN. */
    @Volatile private var useWifi = true
    private var multicastLock: WifiManager.MulticastLock? = null
    private val ticker = Executors.newSingleThreadScheduledExecutor()
    private val flows = Executors.newCachedThreadPool()
    private val peers = ConcurrentHashMap<String, Peer>()
    private val pending = ConcurrentHashMap<String, LinkedBlockingQueue<String>>()
    private val seen = LinkedHashSet<String>()
    private val seq = AtomicLong(System.currentTimeMillis())
    private val working = AtomicBoolean(false)
    @Volatile private var key = ByteArray(0)
    lateinit var relay: Relay; private set
    lateinit var ble: BleLink; private set
    @Volatile private var lastRelayHello = 0L
    // ---- power: like Apple's Continuity, cheap while nothing happens and fast around a switch ----
    @Volatile private var screenOn = true
    @Volatile private var boostUntil = 0L
    @Volatile private var wasActive = true
    @Volatile private var lastRefresh = 0L
    @Volatile private var lastLanHello = 0L
    /** Screen on, sound playing, a call, or a switch in the last few seconds: check things often. */
    private fun active(): Boolean {
        val now = SystemClock.elapsedRealtime()
        return screenOn || inCall || working.get() || now - lastLoud < 15_000 || now < boostUntil
    }
    /** Something is about to happen (sound started, a handoff message came): be fast for a while. */
    private fun boost(ms: Long = 15_000) {
        boostUntil = maxOf(boostUntil, SystemClock.elapsedRealtime() + ms)
        kick()
    }
    private fun kick() { runCatching { ticker.execute { runCatching { tick() } } } }
    private val screenReceiver = object : BroadcastReceiver() {
        override fun onReceive(c: Context, i: Intent) { screenOn = i.action == Intent.ACTION_SCREEN_ON; kick() }
    }
    private val playbackCallback = object : AudioManager.AudioPlaybackCallback() {
        // An app started or stopped a player: look now (fast) instead of polling all the time.
        override fun onPlaybackConfigChanged(configs: MutableList<android.media.AudioPlaybackConfiguration>?) = boost(10_000)
    }
    private var modeListener: Any? = null
    /** Seconds between hellos on Wi-Fi / through the relay (the relay one only while some device needs it). */
    private fun helloIntervals(): Pair<Int, Int> = if (active()) 2 to 300 else 15 to 600
    private val sentIds = ConcurrentHashMap<String, Int>()
    /** Some device can only be reached through the relay (or none is reachable yet). */
    private fun relayNeeded(): Boolean = allPeers().let { it.isEmpty() || it.any { p -> p.needsRelay } }
    @Volatile private var relayOnline = false
    private val lastReply = ConcurrentHashMap<String, Long>()
    private var netChange: java.util.concurrent.ScheduledFuture<*>? = null
    private val netCallback = object : ConnectivityManager.NetworkCallback() {
        override fun onAvailable(n: Network) = networkChanged()
        override fun onLost(n: Network) = networkChanged()
    }

    /** Wi-Fi path on and the phone on Wi-Fi or Ethernet (mobile data has no local network to find devices on). */
    private val lanUp: Boolean get() = useWifi && runCatching {
        val cm = getSystemService(ConnectivityManager::class.java)
        @Suppress("DEPRECATION")
        cm.allNetworks.any { n -> cm.getNetworkCapabilities(n)?.let { it.hasTransport(NetworkCapabilities.TRANSPORT_WIFI) || it.hasTransport(NetworkCapabilities.TRANSPORT_ETHERNET) } == true }
    }.getOrDefault(true)

    @Synchronized private fun networkChanged() {
        netChange?.cancel(false)
        netChange = ticker.schedule({
            runCatching {
                val lan = lanUp
                Log.i(TAG, "network changed (local network ${if (lan) "up" else "down"})")
                relay.networkChanged()
                // Lost the local network: nothing is reachable over Wi-Fi any more, show it now (not 8 s later).
                if (!lan) peers.values.forEach { it.lastWifi = -1_000_000L }
                sendHello(true)
                listener?.invoke()
            }
        }, 700, TimeUnit.MILLISECONDS)
    }
    @Volatile private var lastBleHello = 0L
    @Volatile private var local: List<Headset> = emptyList()
    @Volatile private var lastLoud = 0L
    @Volatile private var lastQuiet = 0L
    @Volatile private var lostAt = 0L
    private val handledWants = HashMap<String, String?>()
    @Volatile private var suppressUntil = 0L
    @Volatile private var lastFreeTry = 0L
    // Tries for headphones nobody has (switched off, in the case, away) are invisible and back off: 20 s, 40 s, 80 s…
    // up to 10 min after each failure. Sound that starts after a minute of silence gets one try straight away.
    @Volatile private var quietTry = false
    @Volatile private var freeFails = 0
    @Volatile private var nextFreeTry = 0L
    @Volatile private var soundStart = 0L
    @Volatile private var lastLoudBefore = 0L
    @Volatile private var busyFor: Pair<String, Long> = "" to 0L
    @Volatile private var inCall = false
    @Volatile var status = "Starting…"; private set
    private val loud = BooleanArray(6)
    private var loudIdx = 0
    private var ticks = 0

    val selfId get() = prefs.getString("id", "")!!
    val playingHere get() = SystemClock.elapsedRealtime() - lastLoud < 3000
    val busy get() = working.get()

    override fun onBind(intent: Intent?): IBinder? = null

    override fun onCreate() {
        super.onCreate()
        prefs = prefs(this)
        if (prefs.getString("id", "").isNullOrEmpty()) prefs.edit().putString("id", java.util.UUID.randomUUID().toString().replace("-", "").take(12)).apply()
        key = Proto.keyFor(prefs.getString("code", "")!!)
        bt = BtControl(this).also { it.bind() }
        audio = getSystemService(AUDIO_SERVICE) as AudioManager
        createChannels()
        startForeground(1, statusNotification())
        multicastLock = (applicationContext.getSystemService(WIFI_SERVICE) as WifiManager)
            .createMulticastLock("bluehop").apply { setReferenceCounted(false); acquire() }
        registerReceiver(btReceiver, IntentFilter().apply {
            addAction(BluetoothAdapter.ACTION_STATE_CHANGED)
            addAction("android.bluetooth.a2dp.profile.action.CONNECTION_STATE_CHANGED")
            addAction("android.bluetooth.headset.profile.action.CONNECTION_STATE_CHANGED")
        })
        if (prefs.getBoolean("btOffForHandoff", false)) { bt.setEnabled(true); prefs.edit().putBoolean("btOffForHandoff", false).apply() }
        Thread(::receiveLoop, "bluehop-rx").start()
        relay = Relay({ deliver(it, Via.INTERNET, null) }, {
            // Relay just connected: say hello through it now rather than at the next 30 s interval.
            val on = relay.state == "Online"
            if (on != relayOnline) {
                relayOnline = on
                Peer.relayOnline = on
                // Our relay connection dropped: no device is reachable through the internet until it's back.
                if (!on) peers.values.forEach { it.lastInternet = -1_000_000L }
                lastRelayHello = 0L
                flows.execute { sendHello(true) } // also tells nearby devices (beacon) right away
            }
            listener?.invoke()
        })
        ble = BleLink(this, selfId, { deliver(it, Via.BLUETOOTH, null) }, { listener?.invoke() }, ::onBeacon)
        applyPaths()
        runCatching { getSystemService(ConnectivityManager::class.java).registerDefaultNetworkCallback(netCallback) }
        runCatching {
            getSystemService(ConnectivityManager::class.java).registerNetworkCallback(
                android.net.NetworkRequest.Builder().addTransportType(NetworkCapabilities.TRANSPORT_WIFI).build(), netCallback2)
        }
        instance = this // only now: the screens read relay/ble state through it
        screenOn = getSystemService(android.os.PowerManager::class.java).isInteractive
        registerReceiver(screenReceiver, IntentFilter().apply { addAction(Intent.ACTION_SCREEN_ON); addAction(Intent.ACTION_SCREEN_OFF) })
        runCatching { audio.registerAudioPlaybackCallback(playbackCallback, null) }
        if (Build.VERSION.SDK_INT >= 31) runCatching {
            val l = AudioManager.OnModeChangedListener { kick() } // a call ringing or starting
            audio.addOnModeChangedListener(mainExecutor, l); modeListener = l
        }
        loop()
    }

    /** 0.3 s while active, 2 s while idle (and the phone sleeps in between: no wake lock). */
    private fun loop() {
        runCatching { tick() }.onFailure { Log.w(TAG, "tick", it) }
        runCatching { ticker.schedule(::loop, if (active()) 300 else 2_000, TimeUnit.MILLISECONDS) }
    }

    override fun onStartCommand(intent: Intent?, flags: Int, startId: Int): Int {
        when (intent?.action) {
            ACTION_REQUEST -> flows.execute { request(force = true, call = false) }
            ACTION_RELEASE -> flows.execute { selected()?.let { if (it.connected) release(it.mac, null) } }
            ACTION_GIVE -> intent.getStringExtra("mac")?.let { mac -> flows.execute { give(mac) } }
            ACTION_CODE -> { key = Proto.keyFor(prefs.getString("code", "")!!); peers.clear(); applyPaths(); sendHello(true) }
            ACTION_PATHS -> { applyPaths(); sendHello(true) }
        }
        return START_STICKY
    }

    // Wi-Fi joined/lost while mobile data stays the default network.
    private val netCallback2 = object : ConnectivityManager.NetworkCallback() {
        override fun onAvailable(n: Network) = networkChanged()
        override fun onLost(n: Network) = networkChanged()
    }

    override fun onDestroy() {
        runCatching { getSystemService(ConnectivityManager::class.java).run { unregisterNetworkCallback(netCallback); unregisterNetworkCallback(netCallback2) } }
        runCatching { unregisterReceiver(screenReceiver) }
        runCatching { audio.unregisterAudioPlaybackCallback(playbackCallback) }
        if (Build.VERSION.SDK_INT >= 31) (modeListener as? AudioManager.OnModeChangedListener)?.let { l -> runCatching { audio.removeOnModeChangedListener(l) } }
        instance = null
        ticker.shutdownNow(); flows.shutdownNow()
        runCatching { unregisterReceiver(btReceiver) }
        socket?.close(); multicastLock?.release(); bt.close(); relay.stop(); ble.stop()
        super.onDestroy()
    }

    private val btReceiver = object : BroadcastReceiver() {
        override fun onReceive(c: Context, i: Intent) {
            if (i.action == BluetoothAdapter.ACTION_STATE_CHANGED) {
                val st = i.getIntExtra(BluetoothAdapter.EXTRA_STATE, 0)
                if (st == BluetoothAdapter.STATE_ON) { bt.bind(); ble.restart() }
                if (st == BluetoothAdapter.STATE_OFF) ble.restart() // shows "Bluetooth is off"
            }
            ticker.schedule({ refresh() }, 700, TimeUnit.MILLISECONDS)
        }
    }

    // ---------- state ----------

    fun localHeadsets() = local
    fun peers() = peers.values.filter { it.online && it.name.isNotEmpty() }

    /** Every device met with this pair code, reachable right now or not (for the device list). */
    fun allPeers(): List<Peer> {
        val list = peers.values.filter { it.name.isNotEmpty() }.toMutableList()
        val kp = knownPeers()
        kp.keys().forEach { id ->
            if (!peers.containsKey(id)) list += Peer(id).apply { name = kp.getJSONObject(id).optString("name"); plat = kp.getJSONObject(id).optString("plat") }
        }
        return list.sortedWith(compareByDescending<Peer> { it.online }.thenBy { it.name })
    }

    /** Pair code or Bluetooth / internet switches changed. */
    private fun applyPaths() {
        useWifi = prefs.getBoolean("useWifi", true)
        val code = prefs.getString("code", "")!!
        val server = prefs.getString("relayServer", null) ?: DEFAULT_RELAY
        relay.configure(if (code.isNotEmpty() && prefs.getBoolean("useInternet", true)) server else null, code)
        ble.configure(code.isNotEmpty() && prefs.getBoolean("useBluetooth", true), code)
    }

    fun selected(): Headset? {
        val l = local
        val mac = prefs.getString("headset", null)
        return l.firstOrNull { it.mac == mac }
            ?: l.firstOrNull { h -> peers().any { h.mac in it.headsets } }
            ?: l.firstOrNull()
    }

    private fun ownerOf(mac: String) = peers().firstOrNull { it.has(mac) }

    private fun refresh() {
        val now = bt.list()
        val changed = now != local
        local = now
        if (changed) sendHello(true)
        updateStatus()
    }

    /** What the status bar icon shows, so it's readable without opening anything. */
    private enum class Shown(val icon: Int) {
        HERE(R.drawable.ic_state_here), AWAY(R.drawable.ic_state_away), SWITCHING(R.drawable.ic_state_switching),
        ALONE(R.drawable.ic_state_alone), IDLE(R.drawable.ic_state_idle)
    }
    @Volatile private var shown = Shown.IDLE

    private fun updateStatus() {
        val h = selected()
        val handing = !bt.enabled && prefs.getBoolean("btOffForHandoff", false)
        val owner = h?.let { ownerOf(it.mac) }
        val alone = peers().isEmpty() && knownPeers().length() > 0
        val st = when {
            handing -> "Handing headphones over…"
            h == null -> "Pair your headphones with this phone first"
            working.get() && !quietTry -> "Switching ${h.name}…"
            h.connected -> "${h.name}: on this phone".also { freeFails = 0; nextFreeTry = 0L }
            owner != null -> "${h.name}: on ${owner.name}".also { freeFails = 0; nextFreeTry = 0L }
            alone -> "${h.name}: not connected · can't reach your other devices"
            else -> "${h.name}: not connected"
        }
        val sh = when {
            handing || (h != null && working.get() && !quietTry) -> Shown.SWITCHING
            h?.connected == true -> Shown.HERE
            owner != null -> Shown.AWAY
            alone -> Shown.ALONE
            else -> Shown.IDLE
        }
        if (st != status || sh != shown) {
            status = st
            shown = sh
            getSystemService(NotificationManager::class.java).notify(1, statusNotification())
            HopTile.refresh(this)
        }
        listener?.invoke()
    }

    private fun tick() {
        ticks++
        val music = audio.isMusicActive
        if (music && SystemClock.elapsedRealtime() >= boostUntil) boost(10_000)
        loud[loudIdx++ % loud.size] = music
        val sustained = loud.count { it } >= 5
        if (sustained && SystemClock.elapsedRealtime() - lastLoud > 5_000) { lastLoudBefore = lastLoud; soundStart = SystemClock.elapsedRealtime() }
        if (sustained) lastLoud = SystemClock.elapsedRealtime() else lastQuiet = SystemClock.elapsedRealtime()
        val act = active()
        val now = SystemClock.elapsedRealtime()
        if (act != wasActive) {
            wasActive = act
            Log.i(TAG, if (act) "power: active" else "power: idle (screen off, nothing playing)")
            ble.setActive(act)
            // Hearing the other devices' Wi-Fi broadcasts needs Wi-Fi awake; while idle, Bluetooth carries the status.
            runCatching { if (act) multicastLock?.acquire() else multicastLock?.release() }
            sendHello(true) // tells the others our new hello interval, so they don't mark us gone
        }
        if (now - lastRefresh >= (if (act) 900 else 4_000)) { lastRefresh = now; refresh() }
        else if (ticks % 3 == 2) updateStatus()
        if (now - lastLanHello >= helloIntervals().first * 1000L) sendHello()

        val mode = audio.mode
        val callNow = mode == AudioManager.MODE_RINGTONE || mode == AudioManager.MODE_IN_CALL || mode == AudioManager.MODE_IN_COMMUNICATION
        if (callNow && !inCall && prefs.getBoolean("auto", true)) {
            Log.i(TAG, "call: asking for headphones")
            selected()?.let { if (!it.connected) flows.execute { request(force = true, call = true) } }
        }
        inCall = callNow
        if (sustained) autoSwitch()
    }

    private fun autoSwitch() {
        val now = SystemClock.elapsedRealtime()
        if (!prefs.getBoolean("auto", true) || working.get() || now < suppressUntil) return
        val h = selected() ?: return
        if (h.connected) return
        val owner = ownerOf(h.mac)
        if (owner == null) {
            // Nobody has them (off, away, or in the case): an invisible gentle connect try, never a Bluetooth restart,
            // backing off while they don't answer.
            val freshSound = soundStart - lastLoudBefore > 60_000 && now - soundStart < 10_000
            if (now < nextFreeTry && !(freshSound && now - lastFreeTry > 60_000)) return
            lastFreeTry = now
        } else if (lostAt > lastQuiet) {
            // We gave them away and our sound never stopped: don't pull them straight back. Sound that starts
            // again after a pause is a new reason, and takes them.
            return
        }
        Log.i(TAG, "auto: playing here, taking ${h.name}")
        // Like AirPods: the device that starts playing gets the headphones, even from one that's playing too.
        flows.execute { request(force = owner != null, call = false, auto = true) }
    }

    // ---------- handoff ----------

    fun request(force: Boolean, call: Boolean, auto: Boolean = false) {
        val h = selected() ?: run { alert("No headphones", "Pair your headphones with this phone in Bluetooth settings first.", null); return }
        if (!working.compareAndSet(false, true)) return
        try {
            if (h.connected) {
                broadcast(JSONObject().put("type", "want").put("h", h.mac).put("connected", true).put("force", force).put("id", newId()))
                return
            }
            val owners = peers().filter { it.has(h.mac) }
            var released = false
            for (o in owners) {
                val id = newId()
                val q = LinkedBlockingQueue<String>()
                pending[id] = q
                setStatus("Asking ${o.name} for ${h.name}…")
                var reply: String? = null
                for (i in 0 until 3) {
                    send(JSONObject().put("type", "want").put("h", h.mac).put("force", force).put("call", call).put("auto", auto).put("id", id), o)
                    // Over the internet relay a reply takes a second or two longer.
                    val wait = if (o.best == Via.INTERNET) (if (i == 2) 8000L else 2500L) else (if (i == 2) 6000L else 700L)
                    reply = q.poll(wait, TimeUnit.MILLISECONDS)
                    if (reply != null) break
                }
                pending.remove(id)
                if (reply == "released") released = true
                if (reply == "busy") {
                    busyFor = h.mac to SystemClock.elapsedRealtime()
                    if (auto || call) alert("${o.name} is on a call", "${h.name} stay there until it ends. Tap to take them now.", requestIntent(), quiet = call)
                    else alert("${h.name} are playing on ${o.name}", "Tap to move them here anyway.", requestIntent())
                    return
                }
            }
            // Restarting Bluetooth also drops a watch or car for a few seconds, so only do it when we know the headphones
            // are nearby and free (another device just let go of them) or the user asked for them by hand.
            val mayRestart = released || (force && !call && !auto)
            quietTry = auto && owners.isEmpty() && !force && !call
            if (!quietTry) setStatus("Connecting ${h.name}…")
            updateStatus()
            // Every switch says how it went, briefly. Only the quiet retries for headphones nobody has stay silent.
            val ok = connectLocal(h.mac, mayRestart)
            if (quietTry) {
                if (ok) freeFails = 0 else {
                    freeFails++
                    val wait = minOf(600_000L, 20_000L shl minOf(freeFails - 1, 5))
                    nextFreeTry = SystemClock.elapsedRealtime() + wait
                    Log.i(TAG, "auto: ${h.name} didn't answer (off or away?), next quiet try in ${wait / 1000} s")
                }
            }
            if (ok) notice("${h.name} switched to this phone", owners.firstOrNull()?.let { "From ${it.name}" } ?: "Connected", true)
            else if (owners.isNotEmpty() && !mayRestart) notice("Couldn't switch ${h.name} to this phone", "They didn't connect. Tap to try again.", false, requestIntent())
            else if (mayRestart) alert("Tap to connect ${h.name}", "Your phone wouldn't connect them by itself. Tap to open Bluetooth settings.",
                PendingIntent.getActivity(this, 3, Intent(Settings.ACTION_BLUETOOTH_SETTINGS).addFlags(Intent.FLAG_ACTIVITY_NEW_TASK), PendingIntent.FLAG_IMMUTABLE))
        } catch (e: Exception) {
            Log.w(TAG, "request", e)
        } finally {
            working.set(false)
            quietTry = false
            refresh()
        }
    }

    private fun waitFor(ms: Long, cond: () -> Boolean): Boolean {
        val end = SystemClock.elapsedRealtime() + ms
        while (SystemClock.elapsedRealtime() < end) {
            if (cond()) return true
            Thread.sleep(300)
        }
        return cond()
    }

    private fun connectLocal(mac: String, mayRestart: Boolean): Boolean {
        if (bt.isConnected(mac)) return true
        if (bt.tryConnect(mac) && waitFor(5000) { bt.isConnected(mac) }) return true
        if (!mayRestart) { Log.i(TAG, "connect: gentle try failed, not restarting Bluetooth"); return false }
        // Restart Bluetooth: on the way back up the phone reconnects its headphones by itself.
        Log.i(TAG, "connect: restarting Bluetooth")
        if (!bt.setEnabled(false)) return false
        waitFor(5000) { !bt.enabled }
        bt.setEnabled(true)
        return waitFor(12000) { bt.enabled && bt.isConnected(mac) }
    }

    private fun pauseMedia() {
        for (a in listOf(KeyEvent.ACTION_DOWN, KeyEvent.ACTION_UP))
            audio.dispatchMediaKeyEvent(KeyEvent(a, KeyEvent.KEYCODE_MEDIA_PAUSE))
    }

    /** Let go of the headphones. [to] is the device taking them (we wait for it before turning Bluetooth back on). */
    private fun release(mac: String, to: Peer?): Boolean {
        suppressUntil = SystemClock.elapsedRealtime() + 15_000
        pauseMedia()
        if (bt.tryDisconnect(mac) && waitFor(3000) { !bt.isConnected(mac) }) return true
        // No permission to disconnect just the headphones: turn Bluetooth off until the other device has them.
        Log.i(TAG, "release: turning Bluetooth off for the handoff")
        if (!bt.setEnabled(false)) return false
        prefs.edit().putBoolean("btOffForHandoff", true).apply()
        waitFor(5000) { !bt.enabled }
        flows.execute {
            if (to != null) waitFor(15_000) { to.has(mac) } else Thread.sleep(8000)
            Thread.sleep(1500) // let the other device settle its audio link first
            bt.setEnabled(true)
            prefs.edit().putBoolean("btOffForHandoff", false).apply()
        }
        return true
    }

    private fun give(mac: String) {
        release(mac, null)
        broadcast(JSONObject().put("type", "freed").put("h", mac))
    }

    private fun onWant(m: JSONObject, p: Peer) {
        val mac = m.optString("h").uppercase()
        val reqId = m.optString("id")
        val force = m.optBoolean("force"); val call = m.optBoolean("call")
        // The asker repeats a request until it hears back: handle it once, and just answer the repeats.
        synchronized(handledWants) {
            if (handledWants.containsKey(reqId)) {
                handledWants[reqId]?.let { send(JSONObject().put("type", it).put("h", mac).put("id", reqId), p) }
                return
            }
            if (handledWants.size > 200) handledWants.clear()
            handledWants[reqId] = null
        }
        fun answered(a: String) = synchronized(handledWants) { handledWants[reqId] = a }
        val mine = local.firstOrNull { it.mac == mac }
        if (mine == null || !mine.connected) {
            answered("released")
            send(JSONObject().put("type", "released").put("h", mac).put("id", reqId), p)
            return
        }
        val auto = m.optBoolean("auto")
        val byHand = force && !call && !auto
        // A call here comes first: an automatic switch or the other device's own call doesn't take the headphones,
        // only a tap on the other device does.
        if (inCall && !byHand) {
            Log.i(TAG, "${p.name} wants ${mine.name} but there's a call here")
            if (!m.optBoolean("connected")) answered("busy")
            if (!m.optBoolean("connected")) send(JSONObject().put("type", "busy").put("h", mac).put("id", reqId), p)
            return
        }
        if (m.optBoolean("connected")) { pauseMedia(); suppressUntil = SystemClock.elapsedRealtime() + 10_000; return }
        if (playingHere && !force && !call) {
            answered("busy")
            send(JSONObject().put("type", "busy").put("h", mac).put("id", reqId), p)
            alert("${p.name} wants ${mine.name}", "Tap to give them away.", PendingIntent.getService(this, 2,
                Intent(this, HopService::class.java).setAction(ACTION_GIVE).putExtra("mac", mac), PendingIntent.FLAG_IMMUTABLE or PendingIntent.FLAG_UPDATE_CURRENT))
            return
        }
        Log.i(TAG, "releasing ${mine.name} to ${p.name}")
        setStatus("Moving ${mine.name} to ${p.name}…")
        pauseMedia()
        if (bt.tryDisconnect(mac) && waitFor(3000) { !bt.isConnected(mac) }) {
            answered("released")
            send(JSONObject().put("type", "released").put("h", mac).put("id", reqId), p)
        } else {
            // Answer before Bluetooth goes off, so the asker starts connecting right away.
            answered("released")
            send(JSONObject().put("type", "released").put("h", mac).put("id", reqId), p)
            release(mac, p)
        }
        lostAt = SystemClock.elapsedRealtime()
        // Say how it went once the other device reports them (its beacon or hello says so within seconds).
        waitFor(15_000) { p.has(mac) }
        if (p.has(mac)) notice("${mine.name} switched to ${p.name}", "Playback here was paused. Tap to take them back.", true, requestIntent())
        else notice("Couldn't switch ${mine.name} to ${p.name}", "${p.name} didn't connect them. Tap to take them back.", false, requestIntent())
    }

    // ---------- network ----------

    // Short, so it fits in a Bluetooth beacon.
    private fun newId() = Beacon.newRequestId()

    // ---------- Bluetooth beacons ----------

    /** Sender hash (as in beacons) -> device id, for devices heard from or met before. */
    private val idByHash = ConcurrentHashMap<String, String>()

    private fun knownPeers(): JSONObject = runCatching { JSONObject(prefs.getString("knownPeers", "{}")!!) }.getOrDefault(JSONObject())

    private fun idOfHash(hash: String): String? {
        idByHash[hash]?.let { return it }
        knownPeers().keys().forEach { idByHash.putIfAbsent(BleLink.hex(BleLink.hashOf(it)), it) }
        return idByHash[hash]
    }

    private fun onBeacon(b: ByteArray) {
        runCatching {
            if (!prefs.getBoolean("useBluetooth", true)) return
            val m = Beacon.decode(key, BleLink.tagFor(prefs.getString("code", "")!!), selfId, b, ::idOfHash, local.map { it.mac }) ?: return
            deliverJson(m, Via.BLUETOOTH, null)
        }.onFailure { Log.w(TAG, "beacon", it) }
    }

    private fun pack(m: JSONObject) =
        Proto.encode(key, m.put("v", 1).put("from", selfId).put("seq", seq.incrementAndGet()).put("ts", System.currentTimeMillis()).toString())

    private fun sendRaw(bytes: ByteArray, to: InetAddress) {
        if (!useWifi) return
        runCatching { socket?.send(DatagramPacket(bytes, bytes.size, to, Proto.PORT)) }
    }

    private fun lanBroadcast(packet: String) {
        val b = packet.toByteArray()
        flows.execute {
            val targets = mutableSetOf<InetAddress>(InetAddress.getByName("255.255.255.255"))
            runCatching {
                for (ni in NetworkInterface.getNetworkInterfaces()) {
                    if (!ni.isUp || ni.isLoopback) continue
                    ni.interfaceAddresses.mapNotNullTo(targets) { it.broadcast }
                }
            }
            targets.forEach { sendRaw(b, it) }
        }
    }

    /** To one device, on every path that reaches it (the receiver drops the copies). */
    fun send(m: JSONObject, to: Peer) {
        val p = pack(m.put("to", to.id))
        ble.queueBeacon(JSONObject(m.toString()))
        val lan = to.lan
        if (lan != null && to.fresh(Via.WIFI)) { val b = p.toByteArray(); flows.execute { sendRaw(b, lan) } } else lanBroadcast(p)
        ble.send(to.id, p)
        // Through the relay when Bluetooth and Wi-Fi don't reach it, or when this is a retry (no answer yet).
        val mid = m.optString("id")
        val retry = mid.isNotEmpty() && sentIds.put(mid, 1) != null
        if (sentIds.size > 200) sentIds.clear()
        if (to.needsRelay || retry) relay.publish(p, essential = true)
    }

    /** To everyone, on every path. */
    fun broadcast(m: JSONObject) {
        val p = pack(m)
        ble.queueBeacon(JSONObject(m.toString()))
        lanBroadcast(p)
        ble.sendAll(p)
        if (relayNeeded()) relay.publish(p, essential = true)
    }

    /** Our hello; "lan"/"net" say which backup paths work here, so other devices can show a ✗ straight away. */
    private fun helloMsg(): JSONObject {
        val hs = JSONArray()
        local.forEach { hs.put(JSONObject().put("h", it.mac).put("n", it.name).put("c", it.connected)) }
        return JSONObject().put("type", "hello").put("name", deviceName(this)).put("plat", "android").put("playing", playingHere)
            .put("call", inCall).put("hs", hs).put("lan", lanUp).put("net", relay.state == "Online")
            .put("li", helloIntervals().first).put("ri", helloIntervals().second)
            // Which paths are switched off here on purpose (shown as "off" rather than as a failure on the other side).
            .put("uw", useWifi).put("ui", prefs.getBoolean("useInternet", true)).put("ub", prefs.getBoolean("useBluetooth", true))
    }

    /** A hello to one device on one path only (to answer a device that just appeared on that path). */
    private fun helloVia(to: Peer, via: Via) {
        val p = pack(helloMsg().put("to", to.id))
        when (via) {
            Via.WIFI -> to.lan?.let { lan -> val b = p.toByteArray(); sendRaw(b, lan) }
            Via.INTERNET -> if (relay.hasSpare && to.needsRelay) relay.publish(p)
            else -> {}
        }
    }

    /** Wi-Fi gets every hello; Bluetooth every 5 s; the relay every 30 s (it allows only a few messages a minute). */
    private fun sendHello(changed: Boolean = false) {
        if (socket == null) return
        val hello = helloMsg()
        // The short form is on air all the time as our Bluetooth beacon; the Bluetooth connection only carries the
        // full hello (names, headphone lists) every 30 s.
        ble.setBeaconState(JSONObject(hello.toString()))
        val p = pack(hello)
        val now = SystemClock.elapsedRealtime()
        lastLanHello = now
        lanBroadcast(p)
        // The beacon carries the state; the Bluetooth connection only the full details, now and then.
        val (_, ri) = helloIntervals()
        if (changed || now - lastBleHello > (if (active()) 60_000 else 300_000)) { lastBleHello = now; ble.sendAll(p) }
        // The relay only when it's actually needed: like iCloud for AirPods, not a heartbeat for nearby devices.
        if (relayNeeded() && ((changed && relay.hasSpare && now - lastRelayHello > 60_000) || now - lastRelayHello > ri * 1000L) && relay.publish(p)) lastRelayHello = now
    }

    private fun receiveLoop() {
        val s = runCatching {
            DatagramSocket(null).apply { reuseAddress = true; broadcast = true; bind(InetSocketAddress(Proto.PORT)) }
        }.getOrElse { Log.e(TAG, "bind", it); setStatus("Network port busy — restart the phone"); return }
        socket = s
        val buf = ByteArray(8192)
        while (!s.isClosed) {
            val pkt = DatagramPacket(buf, buf.size)
            try { s.receive(pkt) } catch (e: Exception) { if (s.isClosed) return else continue }
            if (useWifi) deliver(String(pkt.data, 0, pkt.length), Via.WIFI, pkt.address)
        }
    }

    /** Check, de-duplicate and handle a packet from any path. */
    private fun deliver(packet: String, via: Via, from: InetAddress?) {
        runCatching {
            val json = Proto.decode(key, packet) ?: return
            deliverJson(JSONObject(json), via, from)
        }.onFailure { Log.w(TAG, "recv", it) }
    }

    private fun deliverJson(m: JSONObject, via: Via, from: InetAddress?) {
        runCatching {
            val id = m.optString("from")
            if (id.isEmpty() || id == selfId) return
            idByHash[BleLink.hex(BleLink.hashOf(id))] = id
            if (m.has("to") && m.optString("to") != selfId) return
            if (Math.abs(System.currentTimeMillis() - m.optLong("ts")) > 120_000) return
            val p = peers.getOrPut(id) { Peer(id) }
            val now = SystemClock.elapsedRealtime()
            // A device that just showed up on Wi-Fi or the internet: answer on that path at once, so it sees us too
            // without waiting for our next scheduled hello (30 s on the internet).
            if (m.optString("type") == "hello" && via != Via.BLUETOOTH && !p.fresh(via) && now - (lastReply["$id/$via"] ?: -100_000L) > 10_000) {
                lastReply["$id/$via"] = now
                if (via == Via.WIFI) p.lan = from
                flows.execute { runCatching { helloVia(p, via) } }
            }
            when (via) {
                Via.WIFI -> { p.lastWifi = now; p.lan = from }
                Via.BLUETOOTH -> p.lastBluetooth = now
                Via.INTERNET -> p.lastInternet = now
            }
            // A copy that came by another path only tells us that path works.
            val dedupe = id + ":" + m.optLong("seq")
            synchronized(seen) {
                if (!seen.add(dedupe)) return
                if (seen.size > 4000) seen.remove(seen.first())
            }
            handle(m, p, via)
        }.onFailure { Log.w(TAG, "recv", it) }
    }

    private fun handle(m: JSONObject, p: Peer, via: Via) {
        if (m.optString("type") != "hello") boost() // a handoff is going on: be quick
        if (m.has("li")) p.wifiWindow = maxOf(8_000L, m.optLong("li") * 2_500 + 2_000)
        if (m.has("ri")) p.internetWindow = maxOf(75_000L, m.optLong("ri") * 2_500)
        if (m.optString("type") == "hello") {
            // The device says it has lost its network or relay connection: that path is down now.
            if (m.has("lan") && !m.optBoolean("lan")) p.lastWifi = -1_000_000L
            if (m.has("net") && !m.optBoolean("net")) p.lastInternet = -1_000_000L
            if (m.has("net")) p.netUp = m.optBoolean("net")
            if (m.has("uw")) p.wifiOff = !m.optBoolean("uw")
            if (m.has("ui")) p.internetOff = !m.optBoolean("ui")
            if (m.has("ub")) p.bluetoothOff = !m.optBoolean("ub")
        }
        when (m.optString("type")) {
            "hello" -> if (m.optBoolean("partial")) {
                // A Bluetooth beacon: only the state.
                if (p.name.isEmpty()) knownPeers().optJSONObject(p.id)?.let { p.name = it.optString("name"); p.plat = it.optString("plat") }
                if (p.name.isEmpty()) p.name = "Nearby device"
                p.playing = m.optBoolean("playing")
                p.call = m.optBoolean("call")
                val hc = m.optString("hc").ifEmpty { null }
                val hs = p.headsets.mapValues { it.value.first to false }.toMutableMap()
                if (hc != null) hs[hc] = (hs[hc]?.first ?: local.firstOrNull { it.mac == hc }?.name ?: "") to true
                p.headsets = hs
                updateStatus()
            } else {
                val isNew = p.name.isEmpty() || p.name == "Nearby device"
                p.name = m.optString("name", "Device")
                p.plat = m.optString("plat")
                p.playing = m.optBoolean("playing")
                p.call = m.optBoolean("call")
                val kp = knownPeers()
                if (kp.optJSONObject(p.id)?.optString("name") != p.name) {
                    kp.put(p.id, JSONObject().put("name", p.name).put("plat", p.plat))
                    prefs.edit().putString("knownPeers", kp.toString()).apply()
                }
                val arr = m.optJSONArray("hs") ?: JSONArray()
                p.headsets = (0 until arr.length()).associate {
                    val o = arr.getJSONObject(it)
                    o.optString("h").uppercase() to (o.optString("n") to o.optBoolean("c"))
                }
                if (isNew) { Log.i(TAG, "peer ${p.name} (${p.plat}) via $via"); sendHello(true) }
                updateStatus()
            }
            "want" -> flows.execute { onWant(m, p) }
            "freed" -> {
                val (mac, at) = busyFor
                if (mac == m.optString("h").uppercase() && SystemClock.elapsedRealtime() - at < 120_000) {
                    busyFor = "" to 0L
                    flows.execute { request(force = true, call = false) }
                }
            }
            "released", "busy" -> pending[m.optString("id")]?.offer(m.optString("type"))
        }
    }

    // ---------- notifications ----------

    private fun setStatus(s: String) { status = s; listener?.invoke(); HopTile.refresh(this) }

    private fun createChannels() {
        val nm = getSystemService(NotificationManager::class.java)
        // "Low" (not "min") so the status icon shows in the status bar; it changes with the state.
        nm.deleteNotificationChannel("status")
        nm.createNotificationChannel(NotificationChannel("state", "Headphones status", NotificationManager.IMPORTANCE_LOW).apply { setShowBadge(false) })
        // Short pop-up after each switch: heads-up, silent, gone after 4 s.
        nm.createNotificationChannel(NotificationChannel("switch", "Switch results", NotificationManager.IMPORTANCE_HIGH).apply {
            setSound(null, null); enableVibration(false); setShowBadge(false)
        })
        nm.createNotificationChannel(NotificationChannel("alerts", "Headphone handoffs", NotificationManager.IMPORTANCE_HIGH))
        nm.createNotificationChannel(NotificationChannel("info", "Handoff results", NotificationManager.IMPORTANCE_LOW))
    }

    private fun requestIntent() = PendingIntent.getService(this, 1,
        Intent(this, HopService::class.java).setAction(ACTION_REQUEST), PendingIntent.FLAG_IMMUTABLE)

    private fun statusNotification(): Notification =
        Notification.Builder(this, "state")
            .setSmallIcon(shown.icon)
            .setContentTitle(status)
            .setContentText(pathsSummary())
            .setOngoing(true)
            .setContentIntent(PendingIntent.getActivity(this, 0, Intent(this, MainActivity::class.java), PendingIntent.FLAG_IMMUTABLE))
            .addAction(Notification.Action.Builder(null, "Move here", requestIntent()).build())
            .build()

    /** "Bluetooth ✓ · Wi-Fi ✓ · Internet ✗ to Galaxy Book6" for the status notification. */
    private fun pathsSummary(): String {
        val ps = peers()
        if (ps.isEmpty()) return if (knownPeers().length() > 0) "None of your other devices is reachable right now" else "Type your PC's pair code in BlueHop"
        fun mark(v: Via) = if (ps.any { it.fresh(v) }) "✓" else "✗"
        return "Bluetooth ${mark(Via.BLUETOOTH)} · Wi-Fi ${mark(Via.WIFI)} · Internet ${mark(Via.INTERNET)} · ${ps.size} device${if (ps.size == 1) "" else "s"}"
    }

    /** The short result after a switch: pops up, then goes away by itself. ok: true worked, false didn't, null info. */
    private fun notice(title: String, text: String, ok: Boolean?, tap: PendingIntent? = null) {
        val n = Notification.Builder(this, "switch")
            .setSmallIcon(when (ok) { true -> R.drawable.ic_state_here; false -> R.drawable.ic_state_alone; null -> R.drawable.ic_hop })
            .setContentTitle(title)
            .setContentText(text)
            .setAutoCancel(true)
            .setTimeoutAfter(4_000)
            .setCategory(Notification.CATEGORY_STATUS)
            .apply { if (tap != null) setContentIntent(tap) }
            .build()
        getSystemService(NotificationManager::class.java).notify(2, n)
    }

    private fun alert(title: String, text: String, tap: PendingIntent?, quiet: Boolean = false) {
        val n = Notification.Builder(this, if (quiet) "info" else "alerts")
            .setSmallIcon(R.drawable.ic_hop)
            .setContentTitle(title)
            .setContentText(text)
            .setAutoCancel(true)
            .setTimeoutAfter(if (quiet) 6000 else 30_000)
            .apply { if (tap != null) setContentIntent(tap) }
            .build()
        getSystemService(NotificationManager::class.java).notify(2, n)
    }

    companion object {
        const val TAG = "BlueHop"
        /** How often a device playing sound retries headphones that no device has. */
        const val FREE_RETRY_MS = 15_000L
        const val ACTION_REQUEST = "dev.bluehop.REQUEST"
        const val ACTION_RELEASE = "dev.bluehop.RELEASE"
        const val ACTION_GIVE = "dev.bluehop.GIVE"
        const val ACTION_CODE = "dev.bluehop.CODE"
        const val ACTION_PATHS = "dev.bluehop.PATHS"
        const val DEFAULT_RELAY = "https://ntfy.sh"
        @Volatile var instance: HopService? = null
        @Volatile var listener: (() -> Unit)? = null

        fun prefs(c: Context): SharedPreferences = c.getSharedPreferences("bluehop", MODE_PRIVATE)

        fun deviceName(c: Context): String =
            prefs(c).getString("name", null)?.takeIf { it.isNotBlank() }
                ?: Settings.Global.getString(c.contentResolver, Settings.Global.DEVICE_NAME)
                ?: Build.MODEL

        fun start(c: Context, action: String? = null) {
            val i = Intent(c, HopService::class.java).setAction(action)
            if (Build.VERSION.SDK_INT >= 26) c.startForegroundService(i) else c.startService(i)
        }
    }
}
