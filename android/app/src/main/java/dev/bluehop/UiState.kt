package dev.bluehop

import android.content.Context
import android.os.PowerManager
import android.os.SystemClock

data class PeerUi(
    val name: String, val android: Boolean, val hasHeadphones: Boolean, val playing: Boolean, val knowsHeadphones: Boolean,
    val via: String = "Wi-Fi",
    val online: Boolean = true,
    val call: Boolean = false,
    /** Which ways reach this device right now, Bluetooth first. */
    /** Each way to reach the device: true = works now, false = not right now, null = switched off (here or there). */
    val paths: List<Pair<String, Boolean?>> = listOf("Bluetooth" to true, "Wi-Fi" to true, "Internet" to true),
)

/** Everything the screens show, read from the running service (or made up for screenshots in demo mode). */
data class UiState(
    val running: Boolean,
    val code: String,
    val phoneName: String,
    val status: String,
    val headsets: List<Headset>,
    val selected: Headset?,
    val ownerName: String?,
    val busy: Boolean,
    val playingHere: Boolean,
    val peers: List<PeerUi>,
    val auto: Boolean,
    val backgroundAllowed: Boolean,
    val useWifi: Boolean = true,
    val useBluetooth: Boolean = true,
    val useInternet: Boolean = true,
    val bluetoothState: String = "On",
    val internetState: String = "Online",
) {
    val connectedHere get() = selected?.connected == true

    companion object {
        fun read(c: Context, demo: Boolean): UiState {
            val prefs = HopService.prefs(c)
            val bg = c.getSystemService(PowerManager::class.java).isIgnoringBatteryOptimizations(c.packageName)
            if (demo) return demo(prefs.getBoolean("auto", true))
            val svc = HopService.instance
            val sel = svc?.selected()
            val peers = svc?.allPeers().orEmpty()
            return UiState(
                running = svc != null,
                code = prefs.getString("code", "")!!,
                phoneName = HopService.deviceName(c),
                status = svc?.status ?: "",
                headsets = svc?.localHeadsets().orEmpty(),
                selected = sel,
                ownerName = sel?.let { s -> peers.firstOrNull { it.has(s.mac) }?.name },
                busy = svc?.busy == true,
                playingHere = svc?.playingHere == true,
                peers = peers.map { p ->
                    PeerUi(p.name, p.plat == "android", sel != null && p.has(sel.mac), p.playing,
                        sel == null || p.headsets.isEmpty() || p.headsets.containsKey(sel.mac),
                        when (p.best) { Via.WIFI -> "Wi-Fi"; Via.BLUETOOTH -> "Bluetooth"; Via.INTERNET -> "Internet" },
                        online = p.online, call = p.call,
                        paths = listOf(
                            "Bluetooth" to p.fresh(Via.BLUETOOTH).takeUnless { !prefs.getBoolean("useBluetooth", true) || p.bluetoothOff },
                            "Wi-Fi" to p.fresh(Via.WIFI).takeUnless { !prefs.getBoolean("useWifi", true) || p.wifiOff },
                            "Internet" to p.fresh(Via.INTERNET).takeUnless { !prefs.getBoolean("useInternet", true) || p.internetOff }))
                },
                auto = prefs.getBoolean("auto", true),
                backgroundAllowed = bg,
                useWifi = prefs.getBoolean("useWifi", true),
                useBluetooth = prefs.getBoolean("useBluetooth", true),
                useInternet = prefs.getBoolean("useInternet", true),
                bluetoothState = svc?.ble?.state ?: "Off",
                internetState = svc?.relay?.let { if (SystemClock.elapsedRealtime() < it.blockedUntil) "Limit" else it.state } ?: "Off",
            )
        }

        private fun demo(auto: Boolean): UiState {
            val buds = Headset("407218BEC6BF", "OnePlus Buds Pro 3", false)
            return UiState(
                running = true, code = "K7Q2-M9XP", phoneName = "Galaxy S25", status = "",
                headsets = listOf(buds, Headset("74CA60245472", "Move 2 (SONOS 5472)", false)),
                selected = buds, ownerName = "Galaxy Book6", busy = false, playingHere = false,
                peers = listOf(
                    PeerUi("Galaxy Book6", false, hasHeadphones = true, playing = true, knowsHeadphones = true, via = "Bluetooth",
                        paths = listOf("Bluetooth" to true, "Wi-Fi" to true, "Internet" to true)),
                    PeerUi("Office desktop", false, hasHeadphones = false, playing = false, knowsHeadphones = true, via = "Internet",
                        paths = listOf("Bluetooth" to false, "Wi-Fi" to null, "Internet" to true)),
                ),
                auto = auto, backgroundAllowed = true,
            )
        }
    }
}
