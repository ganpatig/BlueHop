package dev.bluehop

import android.annotation.SuppressLint
import android.bluetooth.BluetoothA2dp
import android.bluetooth.BluetoothAdapter
import android.bluetooth.BluetoothClass
import android.bluetooth.BluetoothDevice
import android.bluetooth.BluetoothHeadset
import android.bluetooth.BluetoothManager
import android.bluetooth.BluetoothProfile
import android.content.Context
import android.util.Log

data class Headset(val mac: String, val name: String, val connected: Boolean)

/**
 * Bluetooth headphone control for a normal (non-system) app. Android has no public "connect these headphones"
 * call, so this tries, in order: the hidden profile connect/disconnect (works on many phones up to Android 12),
 * then restarting Bluetooth (a restart makes the phone drop / auto-reconnect its headphones; allowed because
 * the app targets SDK 32).
 */
@SuppressLint("MissingPermission")
class BtControl(private val ctx: Context) {
    private val adapter: BluetoothAdapter? = (ctx.getSystemService(Context.BLUETOOTH_SERVICE) as BluetoothManager).adapter
    @Volatile private var a2dp: BluetoothA2dp? = null
    @Volatile private var headset: BluetoothHeadset? = null

    fun bind() {
        val a = adapter ?: return
        if (!a.isEnabled) return
        val l = object : BluetoothProfile.ServiceListener {
            override fun onServiceConnected(profile: Int, proxy: BluetoothProfile) {
                if (profile == BluetoothProfile.A2DP) a2dp = proxy as BluetoothA2dp
                if (profile == BluetoothProfile.HEADSET) headset = proxy as BluetoothHeadset
            }
            override fun onServiceDisconnected(profile: Int) {
                if (profile == BluetoothProfile.A2DP) a2dp = null
                if (profile == BluetoothProfile.HEADSET) headset = null
            }
        }
        runCatching { a.getProfileProxy(ctx, l, BluetoothProfile.A2DP) }
        runCatching { a.getProfileProxy(ctx, l, BluetoothProfile.HEADSET) }
    }

    val enabled get() = adapter?.isEnabled == true

    fun list(): List<Headset> = runCatching {
        val a = adapter ?: return emptyList()
        if (!a.isEnabled) return emptyList()
        val connected = (a2dp?.connectedDevices.orEmpty() + headset?.connectedDevices.orEmpty()).map { it.address }.toSet()
        a.bondedDevices.orEmpty()
            .filter { it.bluetoothClass?.majorDeviceClass == BluetoothClass.Device.Major.AUDIO_VIDEO || it.address in connected }
            .map { Headset(Proto.mac(it.address), it.name ?: it.address, it.address in connected) }
    }.getOrElse { Log.w(TAG, "list", it); emptyList() }

    private fun device(mac: String): BluetoothDevice? =
        adapter?.bondedDevices?.firstOrNull { Proto.mac(it.address) == mac }

    fun isConnected(mac: String) = list().any { it.mac == mac && it.connected }

    /** Hidden-API connect / disconnect on both audio profiles. True if a call went through. */
    private fun profileCall(method: String, mac: String): Boolean {
        val d = device(mac) ?: return false
        var ok = false
        for (p in listOfNotNull(a2dp, headset)) {
            runCatching {
                val r = p.javaClass.getMethod(method, BluetoothDevice::class.java).invoke(p, d)
                Log.i(TAG, "$method via ${p.javaClass.simpleName}: $r")
                ok = ok || r == true
            }.onFailure { Log.i(TAG, "$method via ${p.javaClass.simpleName} not allowed: ${it.cause ?: it}") }
        }
        return ok
    }

    fun tryConnect(mac: String) = profileCall("connect", mac)
    fun tryDisconnect(mac: String) = profileCall("disconnect", mac)

    @Suppress("DEPRECATION")
    fun setEnabled(on: Boolean): Boolean = runCatching {
        val a = adapter ?: return false
        if (on) a.enable() else a.disable()
    }.getOrElse { Log.w(TAG, "setEnabled($on)", it); false }

    fun close() {
        runCatching { adapter?.closeProfileProxy(BluetoothProfile.A2DP, a2dp) }
        runCatching { adapter?.closeProfileProxy(BluetoothProfile.HEADSET, headset) }
    }

    companion object { const val TAG = "BlueHop" }
}
