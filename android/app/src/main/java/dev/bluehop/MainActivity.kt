package dev.bluehop

import android.Manifest
import android.app.StatusBarManager
import android.content.ComponentName
import android.content.Intent
import android.content.pm.PackageManager
import android.graphics.drawable.Icon
import android.net.Uri
import android.os.Build
import android.os.Bundle
import android.provider.Settings
import android.widget.Toast
import androidx.activity.ComponentActivity
import androidx.activity.compose.BackHandler
import androidx.activity.compose.setContent
import androidx.activity.enableEdgeToEdge
import androidx.compose.animation.AnimatedContent
import androidx.compose.animation.fadeIn
import androidx.compose.animation.fadeOut
import androidx.compose.animation.slideInHorizontally
import androidx.compose.animation.slideOutHorizontally
import androidx.compose.animation.togetherWith
import androidx.compose.runtime.*
import androidx.compose.runtime.saveable.rememberSaveable
import kotlinx.coroutines.delay

class MainActivity : ComponentActivity() {
    private var tick by mutableIntStateOf(0)
    private val demo get() = intent?.getBooleanExtra("demo", false) == true

    override fun onCreate(savedInstanceState: Bundle?) {
        enableEdgeToEdge()
        super.onCreate(savedInstanceState)
        val prefs = HopService.prefs(this)
        if (!demo && !prefs.getString("code", "").isNullOrEmpty()) ensurePermission { HopService.start(this) }
        val version = packageManager.getPackageInfo(packageName, 0).versionName ?: ""

        setContent {
            BlueHopTheme {
                var screen by rememberSaveable { mutableStateOf(intent?.getStringExtra("screen") ?: "home") }
                val state = remember(tick) { UiState.read(this, demo) }
                LaunchedEffect(Unit) { while (true) { delay(1000); tick++ } }

                val actions = remember { makeActions { screen = it } }
                BackHandler(enabled = screen != "home") { screen = "home" }
                AnimatedContent(
                    targetState = screen, label = "screen",
                    transitionSpec = {
                        if (targetState == "settings") (slideInHorizontally { it / 4 } + fadeIn()) togetherWith (slideOutHorizontally { -it / 4 } + fadeOut())
                        else (slideInHorizontally { -it / 4 } + fadeIn()) togetherWith (slideOutHorizontally { it / 4 } + fadeOut())
                    },
                ) { s ->
                    if (s == "settings") SettingsScreen(state, actions, version) else HomeScreen(state, actions)
                }
            }
        }
    }

    private fun makeActions(go: (String) -> Unit): Actions {
        val prefs = HopService.prefs(this)
        return Actions(
            move = { ensurePermission { HopService.start(this, HopService.ACTION_REQUEST) } },
            disconnect = { HopService.start(this, HopService.ACTION_RELEASE) },
            selectHeadset = { mac: String -> prefs.edit().putString("headset", mac).apply(); tick++ },
            setAuto = { on: Boolean -> prefs.edit().putBoolean("auto", on).apply(); tick++ },
            setWifi = { on: Boolean -> prefs.edit().putBoolean("useWifi", on).apply(); HopService.start(this, HopService.ACTION_PATHS); tick++ },
            setBluetooth = { on: Boolean -> prefs.edit().putBoolean("useBluetooth", on).apply(); HopService.start(this, HopService.ACTION_PATHS); tick++ },
            setInternet = { on: Boolean -> prefs.edit().putBoolean("useInternet", on).apply(); HopService.start(this, HopService.ACTION_PATHS); tick++ },
            saveCode = { c: String ->
                // A new group: forget the devices met with the old code.
                prefs.edit().putString("code", c.trim()).remove("knownPeers").apply()
                ensurePermission { HopService.start(this, HopService.ACTION_CODE) }
                tick++
            },
            saveName = { n: String -> prefs.edit().putString("name", n).apply(); tick++ },
            allowBackground = {
                runCatching { startActivity(Intent(Settings.ACTION_REQUEST_IGNORE_BATTERY_OPTIMIZATIONS, Uri.parse("package:$packageName"))) }
            },
            addTile = if (Build.VERSION.SDK_INT >= 33) { { addTile() } } else null,
            bluetoothSettings = { startActivity(Intent(Settings.ACTION_BLUETOOTH_SETTINGS)) },
            openSettings = { go("settings") },
            back = { go("home") },
        )
    }

    override fun onResume() {
        super.onResume()
        HopService.listener = { runOnUiThread { tick++ } }
        tick++
    }

    override fun onPause() {
        HopService.listener = null
        super.onPause()
    }

    private fun addTile() {
        if (Build.VERSION.SDK_INT < 33) return
        getSystemService(StatusBarManager::class.java).requestAddTileService(
            ComponentName(this, HopTile::class.java), "Headphones here",
            Icon.createWithResource(this, R.drawable.ic_hop), mainExecutor,
        ) { }
    }

    private var afterPermission: (() -> Unit)? = null

    private fun neededPermissions(): Array<String> {
        val all = if (Build.VERSION.SDK_INT >= 31) listOf(
            Manifest.permission.BLUETOOTH_CONNECT, Manifest.permission.BLUETOOTH_SCAN, Manifest.permission.BLUETOOTH_ADVERTISE,
        ) else listOf(Manifest.permission.ACCESS_FINE_LOCATION)
        return all.filter { checkSelfPermission(it) != PackageManager.PERMISSION_GRANTED }.toTypedArray()
    }

    private fun ensurePermission(then: () -> Unit) {
        val need = neededPermissions()
        if (need.isNotEmpty()) {
            afterPermission = then
            requestPermissions(need, 1)
        } else then()
    }

    @Deprecated("Deprecated in Java")
    override fun onRequestPermissionsResult(requestCode: Int, permissions: Array<String>, grantResults: IntArray) {
        super.onRequestPermissionsResult(requestCode, permissions, grantResults)
        val connectOk = Build.VERSION.SDK_INT < 31 || checkSelfPermission(Manifest.permission.BLUETOOTH_CONNECT) == PackageManager.PERMISSION_GRANTED
        if (connectOk) { afterPermission?.invoke(); HopService.start(this, HopService.ACTION_PATHS) }
        else Toast.makeText(this, "BlueHop needs the Nearby devices permission to control your headphones", Toast.LENGTH_LONG).show()
        afterPermission = null
    }
}
