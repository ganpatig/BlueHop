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
class BleLink(private val ctx: Context, private val selfId: String, private val deliver: (String) -> Unit, private val onState: () -> Unit) {
    private val manager = ctx.getSystemService(Context.BLUETOOTH_SERVICE) as BluetoothManager
    @Volatile var state = "Off"; private set
    @Volatile private var enabled = false
    @Volatile private var tag = ByteArray(4)
    private val selfHash = hashOf(selfId)
    private var server: BluetoothGattServer? = null
    private val nearby = ConcurrentHashMap<String, Pair<String, Long>>() // device hash -> (address, seen)
    private val links = ConcurrentHashMap<String, Link>()
    private val partial = ConcurrentHashMap<String, Array<ByteArray?>>()
    private val prepared = ConcurrentHashMap<String, ByteArrayOutputStream>()
    private val io = Executors.newSingleThreadExecutor()
    private val msgId = AtomicInteger(0)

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
                AdvertiseSettings.Builder().setAdvertiseMode(AdvertiseSettings.ADVERTISE_MODE_BALANCED)
                    .setTxPowerLevel(AdvertiseSettings.ADVERTISE_TX_POWER_MEDIUM).setConnectable(true).build(),
                AdvertiseData.Builder().setIncludeDeviceName(false).addServiceData(ParcelUuid(SERVICE), tag + selfHash).build(),
                advertiseCallback,
            )
            adapter.bluetoothLeScanner?.startScan(
                listOf(ScanFilter.Builder().setServiceData(ParcelUuid(SERVICE), tag, byteArrayOf(-1, -1, -1, -1)).build()),
                ScanSettings.Builder().setScanMode(ScanSettings.SCAN_MODE_BALANCED).build(),
                scanCallback,
            )
            setState(if (adv == null) "Send only" else "On")
        } catch (e: SecurityException) {
            setState("Needs permission")
        } catch (e: Exception) {
            Log.w(TAG, "ble start", e); setState("Unavailable")
        }
    }

    fun stop() = io.execute { stopNow(); setState("Off") }

    private fun stopNow() {
        val adapter = manager.adapter
        runCatching { adapter?.bluetoothLeAdvertiser?.stopAdvertising(advertiseCallback) }
        runCatching { adapter?.bluetoothLeScanner?.stopScan(scanCallback) }
        runCatching { server?.close() }
        server = null
        links.values.forEach { runCatching { it.gatt.close() } }
        links.clear()
    }

    private val advertiseCallback = object : AdvertiseCallback() {
        override fun onStartFailure(errorCode: Int) { Log.i(TAG, "advertise failed $errorCode"); setState("Send only") }
    }

    private val scanCallback = object : ScanCallback() {
        override fun onScanResult(callbackType: Int, r: ScanResult) {
            val d = r.scanRecord?.getServiceData(ParcelUuid(SERVICE)) ?: return
            if (d.size < 8 || !d.copyOfRange(0, 4).contentEquals(tag)) return
            val dev = hex(d.copyOfRange(4, 8))
            if (dev == hex(selfHash)) return
            nearby[dev] = r.device.address to SystemClock.elapsedRealtime()
        }
    }

    fun isNearby(peerId: String) = nearby[hex(hashOf(peerId))]?.let { SystemClock.elapsedRealtime() - it.second < 30_000 } == true

    private fun fresh() = nearby.values.filter { SystemClock.elapsedRealtime() - it.second < 30_000 }.map { it.first }

    fun sendAll(packet: String) { if (enabled) fresh().forEach { a -> io.execute { write(a, packet) } } }

    fun send(peerId: String, packet: String) {
        if (!enabled) return
        val n = nearby[hex(hashOf(peerId))] ?: return
        if (SystemClock.elapsedRealtime() - n.second < 30_000) io.execute { write(n.first, packet) }
    }

    // ---------- client (sending) ----------

    private fun write(address: String, packet: String) {
        val link = link(address) ?: return
        val data = packet.toByteArray()
        val per = link.chunk
        val count = (data.size + per - 1) / per
        if (count > 255) return
        val id = msgId.incrementAndGet() and 0xFFFF
        for (i in 0 until count) {
            val part = data.copyOfRange(i * per, minOf(data.size, (i + 1) * per))
            val chunk = byteArrayOf(id.toByte(), (id shr 8).toByte(), i.toByte(), count.toByte()) + part
            link.written = CountDownLatch(1); link.writeOk = false
            val ch = link.ch ?: return drop(address)
            val started = if (Build.VERSION.SDK_INT >= 33) {
                link.gatt.writeCharacteristic(ch, chunk, BluetoothGattCharacteristic.WRITE_TYPE_DEFAULT) == 0
            } else {
                @Suppress("DEPRECATION")
                run { ch.writeType = BluetoothGattCharacteristic.WRITE_TYPE_DEFAULT; ch.value = chunk; link.gatt.writeCharacteristic(ch) }
            }
            if (!started || !link.written.await(3, TimeUnit.SECONDS) || !link.writeOk) return drop(address)
        }
        link.lastUse = SystemClock.elapsedRealtime()
        // Close links nobody used for a while.
        links.entries.filter { SystemClock.elapsedRealtime() - it.value.lastUse > 60_000 }.forEach { drop(it.key) }
    }

    private fun drop(address: String) { links.remove(address)?.let { runCatching { it.gatt.close() } } }

    private fun link(address: String): Link? {
        links[address]?.let { if (!it.dead) return it else drop(address) }
        val dev = manager.adapter?.getRemoteDevice(address) ?: return null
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
        if (!l.connected.await(6, TimeUnit.SECONDS) || l.dead) { runCatching { gatt.close() }; return null }
        if (gatt.requestMtu(247)) l.mtu.await(2, TimeUnit.SECONDS)
        if (!gatt.discoverServices() || !l.services.await(5, TimeUnit.SECONDS) || l.ch == null) { runCatching { gatt.close() }; return null }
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
