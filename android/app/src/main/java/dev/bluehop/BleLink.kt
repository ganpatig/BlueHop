package dev.bluehop

import android.annotation.SuppressLint
import android.bluetooth.BluetoothDevice
import android.bluetooth.BluetoothGatt
import android.bluetooth.BluetoothGattCallback
import android.bluetooth.BluetoothGattCharacteristic
import android.bluetooth.BluetoothGattServer
import android.bluetooth.BluetoothGattServerCallback
import android.bluetooth.BluetoothGattService
import android.bluetooth.BluetoothManager
import android.bluetooth.BluetoothProfile
import android.bluetooth.le.AdvertiseCallback
import android.bluetooth.le.AdvertiseData
import android.bluetooth.le.AdvertiseSettings
import android.bluetooth.le.AdvertisingSet
import android.bluetooth.le.AdvertisingSetCallback
import android.bluetooth.le.AdvertisingSetParameters
import android.bluetooth.le.ScanCallback
import android.bluetooth.le.ScanFilter
import android.bluetooth.le.ScanResult
import android.bluetooth.le.ScanSettings
import android.content.Context
import android.os.Build
import android.os.ParcelUuid
import android.os.SystemClock
import android.util.Log
import java.io.ByteArrayOutputStream
import java.security.MessageDigest
import java.util.UUID
import java.util.concurrent.ConcurrentHashMap
import java.util.concurrent.CountDownLatch
import java.util.concurrent.Executors
import java.util.concurrent.ScheduledExecutorService
import org.json.JSONObject
import java.util.concurrent.TimeUnit
import java.util.concurrent.atomic.AtomicInteger
import javax.crypto.Mac
import javax.crypto.spec.SecretKeySpec

/**
 * Bluetooth LE path between your own devices, identical to the Windows app: advertise the BlueHop service with
 * 8 bytes of service data (group tag from the pair code + hash of the device id), run a GATT server with one writable
 * characteristic, and write messages to the other device in chunks of [msgId u16 LE][index][count][data].
 */
@SuppressLint("MissingPermission")
class BleLink(
    private val ctx: Context, private val selfId: String, private val deliver: (String) -> Unit, private val onState: () -> Unit,
    /** A BlueHop beacon with our group tag was heard (24 bytes, see Beacon). */
    private val onBeacon: (ByteArray) -> Unit = {},
) {
    private val manager = ctx.getSystemService(Context.BLUETOOTH_SERVICE) as BluetoothManager
    @Volatile var state = "Off"; private set
    @Volatile private var enabled = false
    @Volatile private var tag = ByteArray(4)
    private val selfHash = hashOf(selfId)
    private var server: BluetoothGattServer? = null
    // device hash -> every address it was heard from lately (a PC can advertise from two), with when
    private val nearby = ConcurrentHashMap<String, ConcurrentHashMap<String, Pair<BluetoothDevice, Long>>>()
    private val lastGood = ConcurrentHashMap<String, String>()    // device hash -> address that worked last
    private val failedUntil = ConcurrentHashMap<String, Long>()   // device hash -> skip until
    private val links = ConcurrentHashMap<String, Link>()
    private val partial = ConcurrentHashMap<String, Array<ByteArray?>>()
    private val prepared = ConcurrentHashMap<String, ByteArrayOutputStream>()
    private val io = Executors.newSingleThreadExecutor()
    private val msgId = AtomicInteger(0)

    // ---- beacon (connectionless, see Beacon) ----
    @Volatile private var key = ByteArray(32)
    private var beaconSeq = java.util.Random().nextInt(0x10000)
    private var stateMsg: JSONObject? = null
    private var statePayload: ByteArray? = null
    private val beaconQueue = ArrayDeque<JSONObject>()
    private var showing: Pair<ByteArray, Long>? = null
    @Volatile private var advertised: ByteArray? = null
    @Volatile private var beaconSet: AdvertisingSet? = null
    private val beaconTimer: ScheduledExecutorService = Executors.newSingleThreadScheduledExecutor()
    @Volatile private var beaconInterval = -1

    // ---- power (like Apple's Continuity: slow and cheap while nothing happens, fast around a switch) ----
    /** Screen on, playing, on a call, or a switch going on: scan and advertise fast. Otherwise slow. */
    @Volatile private var active = true
    @Volatile private var scanMode = -1
    @Volatile private var lastScanStart = 0L
    @Volatile private var scanRetry: java.util.concurrent.ScheduledFuture<*>? = null

    fun setActive(on: Boolean) {
        if (on == active) return
        active = on
        io.execute { applyScan() }
        beaconTimer.execute { runCatching { beaconTick() } }
    }

    private class Link(val gatt: BluetoothGatt) {
        @Volatile var ch: BluetoothGattCharacteristic? = null
        @Volatile var chunk = 16
        @Volatile var lastUse = SystemClock.elapsedRealtime()
        @Volatile var connected = CountDownLatch(1)
        @Volatile var mtu = CountDownLatch(1)
        @Volatile var services = CountDownLatch(1)
        @Volatile var written = CountDownLatch(1)
        @Volatile var writeOk = false
        @Volatile var dead = false
    }

    private fun setState(s: String) { if (s != state) { state = s; Log.i(TAG, "bluetooth link: $s"); onState() } }

    fun configure(on: Boolean, code: String) {
        enabled = on
        tag = tagFor(code)
        key = Proto.keyFor(code)
        synchronized(beaconQueue) { statePayload = null; stateMsg = null; beaconQueue.clear(); showing = null; advertised = null }
        nearby.clear()
        restart()
    }

    /** (Re)start advertising, scanning and the GATT server, e.g. after Bluetooth was switched back on. */
    fun restart() = io.execute {
        stopNow()
        if (!enabled) { setState("Off"); return@execute }
        val adapter = manager.adapter
        if (adapter == null || !adapter.isEnabled) { setState("Bluetooth is off"); return@execute }
        try {
            server = manager.openGattServer(ctx, serverCallback)?.apply {
                val svc = BluetoothGattService(SERVICE, BluetoothGattService.SERVICE_TYPE_PRIMARY)
                svc.addCharacteristic(BluetoothGattCharacteristic(MESSAGE,
                    BluetoothGattCharacteristic.PROPERTY_WRITE or BluetoothGattCharacteristic.PROPERTY_WRITE_NO_RESPONSE,
                    BluetoothGattCharacteristic.PERMISSION_WRITE))
                addService(svc)
            }
            val adv = adapter.bluetoothLeAdvertiser
            adv?.startAdvertising(
                AdvertiseSettings.Builder().setAdvertiseMode(AdvertiseSettings.ADVERTISE_MODE_LOW_POWER)
                    .setTxPowerLevel(AdvertiseSettings.ADVERTISE_TX_POWER_MEDIUM).setConnectable(true).build(),
                AdvertiseData.Builder().setIncludeDeviceName(false).addServiceData(ParcelUuid(SERVICE), tag + selfHash).build(),
                advertiseCallback,
            )
            // The beacon goes in its own advertising set, so it can change without touching the one above.
            adv?.startAdvertisingSet(
                AdvertisingSetParameters.Builder().setLegacyMode(true).setConnectable(false).setScannable(false)
                    .setInterval(AdvertisingSetParameters.INTERVAL_LOW).setTxPowerLevel(AdvertisingSetParameters.TX_POWER_MEDIUM).build(),
                AdvertiseData.Builder().setIncludeDeviceName(false).addManufacturerData(Beacon.COMPANY, ByteArray(Beacon.SIZE)).build(),
                null, null, null, beaconCallback,
            )
            scanMode = -1
            applyScan()
            setState(if (adv == null) "Send only" else "On")
        } catch (e: SecurityException) {
            setState("Needs permission")
        } catch (e: Exception) {
            Log.w(TAG, "ble start", e); setState("Unavailable")
        }
    }

    /**
     * Scanning with filters runs in the Bluetooth chip; the phone only wakes up for our own devices. Idle: low-power
     * mode (a short listen every few seconds; handoff beacons stay on air 5 s, so they're still heard). Android
     * refuses more than 5 scan starts in 30 s, so mode changes are spaced at least 7 s apart.
     */
    private fun applyScan() {
        if (!enabled) return
        val want = if (active) ScanSettings.SCAN_MODE_BALANCED else ScanSettings.SCAN_MODE_LOW_POWER
        if (want == scanMode) return
        val scanner = manager.adapter?.takeIf { it.isEnabled }?.bluetoothLeScanner ?: return
        val now = SystemClock.elapsedRealtime()
        val wait = lastScanStart + 7_000 - now
        if (wait > 0) {
            if (scanRetry?.isDone != false) scanRetry = beaconTimer.schedule({ io.execute { applyScan() } }, wait, TimeUnit.MILLISECONDS)
            return
        }
        try {
            if (scanMode != -1) runCatching { scanner.stopScan(scanCallback) }
            scanner.startScan(
                listOf(
                    ScanFilter.Builder().setServiceData(ParcelUuid(SERVICE), tag, byteArrayOf(-1, -1, -1, -1)).build(),
                    ScanFilter.Builder().setManufacturerData(Beacon.COMPANY, tag + ByteArray(Beacon.SIZE - 4),
                        byteArrayOf(-1, -1, -1, -1) + ByteArray(Beacon.SIZE - 4)).build(),
                ),
                ScanSettings.Builder().setScanMode(want).build(),
                scanCallback,
            )
            scanMode = want
            lastScanStart = now
            Log.i(TAG, "ble scan: ${if (active) "normal" else "low power"}")
        } catch (e: SecurityException) { setState("Needs permission") }
    }

    fun stop() = io.execute { stopNow(); setState("Off") }

    private fun stopNow() {
        val adapter = manager.adapter
        runCatching { adapter?.bluetoothLeAdvertiser?.stopAdvertising(advertiseCallback) }
        runCatching { adapter?.bluetoothLeAdvertiser?.stopAdvertisingSet(beaconCallback) }
        beaconSet = null; advertised = null
        runCatching { adapter?.bluetoothLeScanner?.stopScan(scanCallback) }
        scanMode = -1; beaconInterval = -1
        runCatching { server?.close() }
        server = null
        links.values.forEach { runCatching { it.gatt.close() } }
        links.clear()
    }

    private val advertiseCallback = object : AdvertiseCallback() {
        override fun onStartFailure(errorCode: Int) { Log.i(TAG, "advertise failed $errorCode"); setState("Send only") }
    }

    private val beaconCallback = object : AdvertisingSetCallback() {
        override fun onAdvertisingSetStarted(set: AdvertisingSet?, txPower: Int, status: Int) {
            if (status == ADVERTISE_SUCCESS) { beaconSet = set; advertised = null; beaconInterval = AdvertisingSetParameters.INTERVAL_LOW; beaconTick() }
            else Log.i(TAG, "ble beacon failed $status")
        }
        override fun onAdvertisingSetStopped(set: AdvertisingSet?) { if (set == beaconSet) beaconSet = null }
    }

    /** Our state (the hello message): on air whenever no handoff message is showing. */
    fun setBeaconState(hello: JSONObject) {
        if (!enabled) return
        synchronized(beaconQueue) {
            val probe = Beacon.encode(key, tag, selfId, 0, hello) ?: return
            val old = stateMsg?.let { Beacon.encode(key, tag, selfId, 0, it) }
            if (statePayload != null && old != null && probe.copyOfRange(10, 20).contentEquals(old.copyOfRange(10, 20))) return
            stateMsg = hello
            beaconSeq = (beaconSeq + 1) and 0xFFFF
            statePayload = Beacon.encode(key, tag, selfId, beaconSeq, hello)
        }
        beaconTimer.execute { runCatching { beaconTick() } }
    }

    /** A handoff message: on air for 5 s (phones scan in ~1 s windows every ~4 s), then the next, then our state. */
    fun queueBeacon(m: JSONObject) {
        if (!enabled) return
        synchronized(beaconQueue) { if (beaconQueue.size > 8) beaconQueue.removeFirst(); beaconQueue.addLast(m) }
        beaconTimer.execute { runCatching { beaconTick() } }
    }

    /** Runs when something changes (no fixed timer): puts the right beacon on air at the right rate. */
    private fun beaconTick() {
        val set = beaconSet ?: return
        val want: ByteArray
        val message: Boolean
        synchronized(beaconQueue) {
            val now = SystemClock.elapsedRealtime()
            val sh = showing
            want = if (sh != null && now - sh.second < 5_000) sh.first else {
                var p: ByteArray? = null
                while (p == null && beaconQueue.isNotEmpty()) {
                    beaconSeq = (beaconSeq + 1) and 0xFFFF
                    p = Beacon.encode(key, tag, selfId, beaconSeq, beaconQueue.removeFirst())
                }
                if (p != null) { showing = p to now; p } else { showing = null; statePayload ?: return }
            }
            message = showing != null
            // Come back when this message's 5 s on air are over.
            showing?.let { beaconTimer.schedule({ runCatching { beaconTick() } }, it.second + 5_050 - now, TimeUnit.MILLISECONDS) }
        }
        // Handoff messages: every 100 ms. Our state: 250 ms while active, 1 s while idle (Apple-like idle rate).
        val interval = when {
            message -> AdvertisingSetParameters.INTERVAL_LOW
            active -> AdvertisingSetParameters.INTERVAL_MEDIUM
            else -> AdvertisingSetParameters.INTERVAL_HIGH
        }
        if (interval != beaconInterval) {
            beaconInterval = interval
            runCatching {
                set.enableAdvertising(false, 0, 0)
                set.setAdvertisingParameters(AdvertisingSetParameters.Builder().setLegacyMode(true).setConnectable(false).setScannable(false)
                    .setInterval(interval).setTxPowerLevel(AdvertisingSetParameters.TX_POWER_MEDIUM).build())
                set.enableAdvertising(true, 0, 0)
            }.onFailure { Log.i(TAG, "ble beacon rate: $it") }
        }
        synchronized(beaconQueue) {
            if (advertised?.contentEquals(want) == true) return
            advertised = want
        }
        set.setAdvertisingData(AdvertiseData.Builder().setIncludeDeviceName(false).addManufacturerData(Beacon.COMPANY, want).build())
    }

    private val scanCallback = object : ScanCallback() {
        override fun onScanResult(callbackType: Int, r: ScanResult) {
            r.scanRecord?.getManufacturerSpecificData(Beacon.COMPANY)?.let { b ->
                if (b.size == Beacon.SIZE && b.copyOfRange(0, 4).contentEquals(tag)) {
                    onBeacon(b)
                    // The PC's beacon address is one more place its GATT server may answer.
                    val dev = hex(b.copyOfRange(4, 8))
                    if (dev != hex(selfHash)) nearby.getOrPut(dev) { ConcurrentHashMap() }[r.device.address] = r.device to SystemClock.elapsedRealtime()
                }
            }
            val d = r.scanRecord?.getServiceData(ParcelUuid(SERVICE)) ?: return
            if (d.size < 8 || !d.copyOfRange(0, 4).contentEquals(tag)) return
            val dev = hex(d.copyOfRange(4, 8))
            if (dev == hex(selfHash)) return
            val addrs = nearby.getOrPut(dev) { ConcurrentHashMap() }
            if (addrs.isEmpty()) Log.i(TAG, "ble: heard device $dev (${r.rssi} dBm)")
            // Keep the BluetoothDevice from the scan: it carries the address type (random vs public).
            addrs[r.device.address] = r.device to SystemClock.elapsedRealtime()
        }
        override fun onScanFailed(errorCode: Int) { Log.i(TAG, "ble scan failed $errorCode") }
    }

    /** Addresses heard in the last 30 s for a device, the one that worked last first. */
    private fun addresses(dev: String): List<BluetoothDevice> {
        val now = SystemClock.elapsedRealtime()
        val m = nearby[dev] ?: return emptyList()
        m.entries.removeIf { now - it.value.second > 30_000 }
        val good = lastGood[dev]
        return m.values.sortedByDescending { if (it.first.address == good) Long.MAX_VALUE else it.second }.map { it.first }
    }

    fun isNearby(peerId: String) = addresses(hex(hashOf(peerId))).isNotEmpty()

    fun sendAll(packet: String) {
        if (!enabled) return
        val now = SystemClock.elapsedRealtime()
        nearby.keys.filter { addresses(it).isNotEmpty() }.forEach { d -> io.execute { write(d, packet, now) } }
    }

    fun send(peerId: String, packet: String) {
        if (!enabled) return
        val d = hex(hashOf(peerId))
        val now = SystemClock.elapsedRealtime()
        if (addresses(d).isNotEmpty()) io.execute { write(d, packet, now) }
    }

    // ---------- client (sending) ----------

    /**
     * One message to one device. Writes run one at a time, so a message that waited too long behind a slow connect is
     * dropped (it also went by Wi-Fi / internet, and hellos repeat), and a device that didn't answer is skipped for
     * 10 s, so failing connects never pile up.
     */
    private fun write(dev: String, packet: String, queuedAt: Long) {
        val now = SystemClock.elapsedRealtime()
        if (now - queuedAt > 8_000 || now < (failedUntil[dev] ?: 0)) return
        var tries = 0
        for (d in addresses(dev)) {
            if (tries++ >= 3 || SystemClock.elapsedRealtime() - queuedAt > 8_000) break
            if (writeTo(d, packet)) { lastGood[dev] = d.address; failedUntil.remove(dev); return }
            drop(d.address)
        }
        failedUntil[dev] = SystemClock.elapsedRealtime() + 10_000
    }

    private fun writeTo(device: BluetoothDevice, packet: String): Boolean {
        val address = device.address
        val link = link(device) ?: return false
        val data = packet.toByteArray()
        val per = link.chunk
        val count = (data.size + per - 1) / per
        if (count > 255) return true
        val id = msgId.incrementAndGet() and 0xFFFF
        for (i in 0 until count) {
            val part = data.copyOfRange(i * per, minOf(data.size, (i + 1) * per))
            val chunk = byteArrayOf(id.toByte(), (id shr 8).toByte(), i.toByte(), count.toByte()) + part
            link.written = CountDownLatch(1); link.writeOk = false
            val ch = link.ch ?: return false
            val started = if (Build.VERSION.SDK_INT >= 33) {
                link.gatt.writeCharacteristic(ch, chunk, BluetoothGattCharacteristic.WRITE_TYPE_DEFAULT) == 0
            } else {
                @Suppress("DEPRECATION")
                run { ch.writeType = BluetoothGattCharacteristic.WRITE_TYPE_DEFAULT; ch.value = chunk; link.gatt.writeCharacteristic(ch) }
            }
            if (!started || !link.written.await(3, TimeUnit.SECONDS) || !link.writeOk) {
                Log.i(TAG, "ble write $address failed"); return false
            }
        }
        link.lastUse = SystemClock.elapsedRealtime()
        // Close links nobody used for a while.
        links.entries.filter { SystemClock.elapsedRealtime() - it.value.lastUse > 60_000 }.forEach { drop(it.key) }
        return true
    }

    private fun drop(address: String) { links.remove(address)?.let { runCatching { it.gatt.close() } } }

    private fun link(dev: BluetoothDevice): Link? {
        val address = dev.address
        links[address]?.let { if (!it.dead) return it else drop(address) }
        var link: Link? = null
        val gatt = dev.connectGatt(ctx, false, object : BluetoothGattCallback() {
            override fun onConnectionStateChange(g: BluetoothGatt, status: Int, newState: Int) {
                val l = link ?: return
                if (newState == BluetoothProfile.STATE_CONNECTED) l.connected.countDown()
                else { l.dead = true; l.connected.countDown(); l.mtu.countDown(); l.services.countDown(); l.written.countDown() }
            }
            override fun onMtuChanged(g: BluetoothGatt, mtu: Int, status: Int) {
                link?.let { if (status == BluetoothGatt.GATT_SUCCESS) it.chunk = minOf(180, mtu - 3 - 4); it.mtu.countDown() }
            }
            override fun onServicesDiscovered(g: BluetoothGatt, status: Int) {
                link?.let { it.ch = g.getService(SERVICE)?.getCharacteristic(MESSAGE); it.services.countDown() }
            }
            override fun onCharacteristicWrite(g: BluetoothGatt, c: BluetoothGattCharacteristic, status: Int) {
                link?.let { it.writeOk = status == BluetoothGatt.GATT_SUCCESS; it.written.countDown() }
            }
        }, BluetoothDevice.TRANSPORT_LE) ?: return null
        link = Link(gatt)
        val l = link
        if (!l.connected.await(6, TimeUnit.SECONDS) || l.dead) { Log.i(TAG, "ble link $address: no connection"); runCatching { gatt.close() }; return null }
        if (gatt.requestMtu(247)) l.mtu.await(2, TimeUnit.SECONDS)
        if (!gatt.discoverServices() || !l.services.await(5, TimeUnit.SECONDS) || l.ch == null) {
            Log.i(TAG, "ble link $address: no BlueHop service"); runCatching { gatt.close() }; return null
        }
        Log.i(TAG, "ble link $address: up")
        links[address] = l
        return l
    }

    // ---------- server (receiving) ----------

    private val serverCallback = object : BluetoothGattServerCallback() {
        override fun onCharacteristicWriteRequest(
            device: BluetoothDevice, requestId: Int, ch: BluetoothGattCharacteristic,
            preparedWrite: Boolean, responseNeeded: Boolean, offset: Int, value: ByteArray?,
        ) {
            if (responseNeeded) runCatching { server?.sendResponse(device, requestId, BluetoothGatt.GATT_SUCCESS, offset, value) }
            val v = value ?: return
            if (preparedWrite) {
                // A long write (the sender couldn't raise the MTU): collect until onExecuteWrite.
                prepared.getOrPut(device.address) { ByteArrayOutputStream() }.write(v)
                return
            }
            chunk(device.address, v)
        }

        override fun onExecuteWrite(device: BluetoothDevice, requestId: Int, execute: Boolean) {
            runCatching { server?.sendResponse(device, requestId, BluetoothGatt.GATT_SUCCESS, 0, null) }
            val buf = prepared.remove(device.address) ?: return
            if (execute) chunk(device.address, buf.toByteArray())
        }
    }

    private fun chunk(address: String, v: ByteArray) {
        if (v.size < 5) return
        val id = (v[0].toInt() and 0xFF) or ((v[1].toInt() and 0xFF) shl 8)
        val idx = v[2].toInt() and 0xFF
        val count = v[3].toInt() and 0xFF
        if (count == 0 || idx >= count) return
        val key = "$address/$id"
        val parts = partial.getOrPut(key) { arrayOfNulls(count) }
        if (parts.size != count) return
        parts[idx] = v.copyOfRange(4, v.size)
        if (parts.any { it == null }) return
        partial.remove(key)
        val all = ByteArrayOutputStream().apply { parts.forEach { write(it!!) } }.toByteArray()
        deliver(String(all))
        if (partial.size > 64) partial.clear()
    }

    companion object {
        const val TAG = "BlueHop"
        val SERVICE: UUID = UUID.fromString("6b1e0f2a-8d4c-4b6e-9a51-3f2c7d9e4b10")
        val MESSAGE: UUID = UUID.fromString("6b1e0f2b-8d4c-4b6e-9a51-3f2c7d9e4b10")

        fun hashOf(id: String): ByteArray = MessageDigest.getInstance("SHA-256").digest(id.toByteArray()).copyOf(4)
        fun tagFor(code: String): ByteArray =
            Mac.getInstance("HmacSHA256").run { init(SecretKeySpec(Proto.keyFor(code), "HmacSHA256")); doFinal("bluehop-ble".toByteArray()) }.copyOf(4)
        fun hex(b: ByteArray) = b.joinToString("") { "%02X".format(it) }
    }
}
