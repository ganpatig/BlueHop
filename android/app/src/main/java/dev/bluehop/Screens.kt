package dev.bluehop

import androidx.compose.animation.animateColorAsState
import androidx.compose.animation.AnimatedVisibility
import androidx.compose.foundation.background
import androidx.compose.foundation.clickable
import androidx.compose.foundation.horizontalScroll
import androidx.compose.foundation.layout.*
import androidx.compose.foundation.rememberScrollState
import androidx.compose.foundation.shape.CircleShape
import androidx.compose.foundation.text.KeyboardOptions
import androidx.compose.foundation.verticalScroll
import androidx.compose.material.icons.Icons
import androidx.compose.material.icons.automirrored.rounded.ArrowBack
import androidx.compose.material.icons.automirrored.rounded.OpenInNew
import androidx.compose.material.icons.rounded.*
import androidx.compose.material3.*
import androidx.compose.runtime.*
import androidx.compose.ui.Alignment
import androidx.compose.ui.Modifier
import androidx.compose.ui.draw.clip
import androidx.compose.ui.graphics.Color
import androidx.compose.ui.graphics.vector.ImageVector
import androidx.compose.ui.input.nestedscroll.nestedScroll
import androidx.compose.ui.text.font.FontFamily
import androidx.compose.ui.text.font.FontWeight
import androidx.compose.ui.text.input.KeyboardCapitalization
import androidx.compose.ui.text.style.TextOverflow
import androidx.compose.ui.unit.dp
import androidx.compose.ui.unit.sp

class Actions(
    val move: () -> Unit,
    val disconnect: () -> Unit,
    val selectHeadset: (String) -> Unit,
    val setAuto: (Boolean) -> Unit,
    val setWifi: (Boolean) -> Unit,
    val setBluetooth: (Boolean) -> Unit,
    val setInternet: (Boolean) -> Unit,
    val saveCode: (String) -> Unit,
    val saveName: (String) -> Unit,
    val allowBackground: () -> Unit,
    val addTile: (() -> Unit)?,
    val bluetoothSettings: () -> Unit,
    val openSettings: () -> Unit,
    val back: () -> Unit,
)

// ------------------------------------------------------------------ Home

@OptIn(ExperimentalMaterial3Api::class)
@Composable
fun HomeScreen(s: UiState, a: Actions) {
    val scroll = TopAppBarDefaults.exitUntilCollapsedScrollBehavior()
    Scaffold(
        modifier = Modifier.nestedScroll(scroll.nestedScrollConnection),
        topBar = {
            LargeTopAppBar(
                title = { Text("BlueHop") },
                actions = {
                    IconButton(onClick = a.openSettings) { Icon(Icons.Rounded.Settings, contentDescription = "Settings") }
                },
                scrollBehavior = scroll,
            )
        },
    ) { pad ->
        Column(
            Modifier.padding(pad).fillMaxSize().verticalScroll(rememberScrollState()).padding(horizontal = 16.dp).padding(bottom = 24.dp),
            verticalArrangement = Arrangement.spacedBy(16.dp),
        ) {
            if (s.code.isEmpty()) SetupCard(a) else {
                HeadphonesCard(s, a)
                if (!s.backgroundAllowed) BackgroundCard(a)
                DevicesCard(s)
                AutoCard(s, a)
            }
        }
    }
}

@Composable
private fun SetupCard(a: Actions) {
    var code by remember { mutableStateOf("") }
    Card(colors = CardDefaults.cardColors(containerColor = MaterialTheme.colorScheme.primaryContainer)) {
        Column(Modifier.padding(24.dp), verticalArrangement = Arrangement.spacedBy(12.dp)) {
            IconCircle(Icons.Rounded.Laptop, MaterialTheme.colorScheme.primary, MaterialTheme.colorScheme.onPrimary, 56.dp)
            Text("Connect to your PC", style = MaterialTheme.typography.headlineSmall)
            Text(
                "Open BlueHop on your PC (headphones icon in the taskbar corner → Settings) and type its pair code here.",
                style = MaterialTheme.typography.bodyMedium,
            )
            CodeField(code) { code = it }
            Button(
                onClick = { a.saveCode(code) }, enabled = Proto.normalize(code).length >= 6,
                modifier = Modifier.fillMaxWidth().height(52.dp),
            ) { Text("Connect") }
        }
    }
}

@Composable
private fun CodeField(value: String, onChange: (String) -> Unit) {
    OutlinedTextField(
        value = value, onValueChange = { onChange(it.uppercase().take(12)) },
        label = { Text("Pair code") }, placeholder = { Text("XXXX-XXXX") }, singleLine = true,
        textStyle = LocalTextStyleMono(),
        keyboardOptions = KeyboardOptions(capitalization = KeyboardCapitalization.Characters, autoCorrectEnabled = false),
        modifier = Modifier.fillMaxWidth(),
    )
}

@Composable
private fun LocalTextStyleMono() = MaterialTheme.typography.titleLarge.copy(fontFamily = FontFamily.Monospace, letterSpacing = 2.sp)

@Composable
private fun HeadphonesCard(s: UiState, a: Actions) {
    val here = s.connectedHere
    val container by animateColorAsState(
        if (here) MaterialTheme.colorScheme.primaryContainer else MaterialTheme.colorScheme.surfaceContainerHigh, label = "card",
    )
    Card(colors = CardDefaults.cardColors(containerColor = container), shape = MaterialTheme.shapes.extraLarge) {
        Column(Modifier.padding(24.dp)) {
            Row(verticalAlignment = Alignment.CenterVertically) {
                IconCircle(
                    Icons.Rounded.Headphones,
                    if (here) MaterialTheme.colorScheme.primary else MaterialTheme.colorScheme.secondaryContainer,
                    if (here) MaterialTheme.colorScheme.onPrimary else MaterialTheme.colorScheme.onSecondaryContainer,
                    64.dp,
                )
                Spacer(Modifier.width(16.dp))
                Column(Modifier.weight(1f)) {
                    Text(
                        s.selected?.name ?: "No headphones", style = MaterialTheme.typography.titleLarge,
                        maxLines = 1, overflow = TextOverflow.Ellipsis,
                    )
                    Spacer(Modifier.height(4.dp))
                    Row(verticalAlignment = Alignment.CenterVertically) {
                        Box(
                            Modifier.size(8.dp).clip(CircleShape)
                                .background(if (here) Color(0xFF34A853) else MaterialTheme.colorScheme.outline),
                        )
                        Spacer(Modifier.width(6.dp))
                        Text(statusLine(s), style = MaterialTheme.typography.bodyMedium, color = MaterialTheme.colorScheme.onSurfaceVariant)
                    }
                }
            }

            if (s.headsets.size > 1) {
                Spacer(Modifier.height(16.dp))
                Row(Modifier.horizontalScroll(rememberScrollState()), horizontalArrangement = Arrangement.spacedBy(8.dp)) {
                    s.headsets.forEach { h ->
                        FilterChip(
                            selected = h.mac == s.selected?.mac, onClick = { a.selectHeadset(h.mac) },
                            label = { Text(h.name, maxLines = 1) },
                            leadingIcon = if (h.mac == s.selected?.mac) { { Icon(Icons.Rounded.Check, null, Modifier.size(18.dp)) } } else null,
                        )
                    }
                }
            }

            Spacer(Modifier.height(20.dp))
            AnimatedVisibility(s.busy) { LinearProgressIndicator(Modifier.fillMaxWidth().padding(bottom = 16.dp)) }
            when {
                s.selected == null -> FilledTonalButton(onClick = a.bluetoothSettings, modifier = Modifier.fillMaxWidth().height(52.dp)) {
                    Icon(Icons.Rounded.Bluetooth, null); Spacer(Modifier.width(8.dp)); Text("Pair headphones")
                }
                here -> OutlinedButton(onClick = a.disconnect, modifier = Modifier.fillMaxWidth().height(52.dp)) {
                    Text("Disconnect from this phone")
                }
                else -> Button(onClick = a.move, enabled = !s.busy, modifier = Modifier.fillMaxWidth().height(52.dp)) {
                    Icon(Icons.Rounded.Headphones, null); Spacer(Modifier.width(8.dp))
                    Text(if (s.busy) "Switching…" else "Use on this phone", style = MaterialTheme.typography.titleSmall)
                }
            }
        }
    }
}

private fun statusLine(s: UiState) = when {
    !s.running -> "Starting…"
    s.selected == null -> "Pair headphones with this phone first"
    s.busy -> s.status.substringAfter(": ")
    s.connectedHere -> if (s.playingHere) "Playing on this phone" else "Connected to this phone"
    s.ownerName != null -> "Connected to ${s.ownerName}"
    else -> "Not connected"
}

@Composable
private fun BackgroundCard(a: Actions) {
    Card(colors = CardDefaults.cardColors(containerColor = MaterialTheme.colorScheme.tertiaryContainer)) {
        Row(Modifier.padding(20.dp), verticalAlignment = Alignment.CenterVertically) {
            Icon(Icons.Rounded.BatteryAlert, null, tint = MaterialTheme.colorScheme.onTertiaryContainer)
            Spacer(Modifier.width(16.dp))
            Column(Modifier.weight(1f)) {
                Text("Keep BlueHop running", style = MaterialTheme.typography.titleSmall, color = MaterialTheme.colorScheme.onTertiaryContainer)
                Text(
                    "Without this, Android may stop BlueHop and switching stops working.",
                    style = MaterialTheme.typography.bodySmall, color = MaterialTheme.colorScheme.onTertiaryContainer,
                )
            }
            Spacer(Modifier.width(8.dp))
            FilledTonalButton(onClick = a.allowBackground) { Text("Allow") }
        }
    }
}

@Composable
private fun DevicesCard(s: UiState) {
    SectionTitle("Your devices")
    Card(colors = CardDefaults.cardColors(containerColor = MaterialTheme.colorScheme.surfaceContainer), shape = MaterialTheme.shapes.large) {
        DeviceRow(Icons.Rounded.Smartphone, "${s.phoneName} (this phone)", if (s.playingHere) "Playing" else "Ready", s.connectedHere)
        s.peers.forEach { p ->
            HorizontalDivider(Modifier.padding(start = 72.dp), color = MaterialTheme.colorScheme.outlineVariant.copy(alpha = 0.5f))
            val detail = when {
                !p.online -> "Can't reach it right now"
                !p.knowsHeadphones -> "${s.selected?.name ?: "Headphones"} not paired with it"
                p.call -> "On a call"
                p.playing -> "Playing"
                else -> "Ready"
            }
            DeviceRow(if (p.android) Icons.Rounded.Smartphone else Icons.Rounded.Laptop, p.name, detail, p.hasHeadphones, p.paths)
        }
        if (s.peers.isEmpty()) {
            HorizontalDivider(Modifier.padding(start = 72.dp), color = MaterialTheme.colorScheme.outlineVariant.copy(alpha = 0.5f))
            ListItem(
                colors = ListItemDefaults.colors(containerColor = Color.Transparent),
                leadingContent = { IconCircle(Icons.Rounded.WifiFind, MaterialTheme.colorScheme.surfaceContainerHighest, MaterialTheme.colorScheme.onSurfaceVariant, 40.dp) },
                headlineContent = { Text("Looking for your devices…") },
                supportingContent = { Text("Install BlueHop on your PC and use the same pair code ${s.code}") },
            )
        }
    }
}

@OptIn(ExperimentalLayoutApi::class)
@Composable
private fun DeviceRow(icon: ImageVector, name: String, detail: String, has: Boolean, paths: List<Pair<String, Boolean?>> = emptyList()) {
    ListItem(
        colors = ListItemDefaults.colors(containerColor = Color.Transparent),
        leadingContent = {
            IconCircle(
                icon,
                if (has) MaterialTheme.colorScheme.primary else MaterialTheme.colorScheme.secondaryContainer,
                if (has) MaterialTheme.colorScheme.onPrimary else MaterialTheme.colorScheme.onSecondaryContainer, 40.dp,
            )
        },
        headlineContent = { Text(name, maxLines = 1, overflow = TextOverflow.Ellipsis) },
        supportingContent = {
            Column {
                // Under the name (not beside it), so long names and large text still fit.
                FlowRow(horizontalArrangement = Arrangement.spacedBy(8.dp), verticalArrangement = Arrangement.spacedBy(4.dp)) {
                    Text(detail, Modifier.align(Alignment.CenterVertically))
                    if (has) Surface(shape = CircleShape, color = MaterialTheme.colorScheme.primaryContainer) {
                        Row(Modifier.padding(horizontal = 10.dp, vertical = 3.dp), verticalAlignment = Alignment.CenterVertically) {
                            Icon(Icons.Rounded.Headphones, null, Modifier.size(14.dp), tint = MaterialTheme.colorScheme.onPrimaryContainer)
                            Spacer(Modifier.width(4.dp))
                            Text("Has headphones", style = MaterialTheme.typography.labelMedium, color = MaterialTheme.colorScheme.onPrimaryContainer, maxLines = 1, softWrap = false)
                        }
                    }
                }
                // A check or a cross for each way this phone reaches the device right now.
                // Each label stays on one line; labels that don't fit go to the next line (large text, narrow screens).
                if (paths.isNotEmpty()) FlowRow(Modifier.padding(top = 4.dp), horizontalArrangement = Arrangement.spacedBy(10.dp), verticalArrangement = Arrangement.spacedBy(2.dp)) {
                    paths.forEach { (name, ok) ->
                        // Switched off on purpose: a dash and "off", so it doesn't look like something is broken.
                        val c = if (ok == true) Color(0xFF2E9E4F) else MaterialTheme.colorScheme.outline
                        Row(verticalAlignment = Alignment.CenterVertically) {
                            Icon(when (ok) { true -> Icons.Rounded.Check; false -> Icons.Rounded.Close; null -> Icons.Rounded.Remove }, null, Modifier.size(14.dp), tint = c)
                            Spacer(Modifier.width(3.dp))
                            Text(if (ok == null) "$name off" else name, style = MaterialTheme.typography.labelSmall, color = c, maxLines = 1, softWrap = false)
                        }
                    }
                }
            }
        },
    )
}

@Composable
private fun AutoCard(s: UiState, a: Actions) {
    Card(colors = CardDefaults.cardColors(containerColor = MaterialTheme.colorScheme.surfaceContainer), shape = MaterialTheme.shapes.large) {
        ListItem(
            modifier = Modifier.clickable { a.setAuto(!s.auto) },
            colors = ListItemDefaults.colors(containerColor = Color.Transparent),
            leadingContent = { Icon(Icons.Rounded.AutoMode, null) },
            headlineContent = { Text("Switch automatically") },
            supportingContent = { Text("When this phone starts playing or a call comes in") },
            trailingContent = { Switch(checked = s.auto, onCheckedChange = a.setAuto) },
        )
    }
}

@Composable
private fun SectionTitle(t: String) = Text(
    t, style = MaterialTheme.typography.titleSmall, color = MaterialTheme.colorScheme.primary,
    modifier = Modifier.padding(start = 4.dp, top = 8.dp, bottom = 0.dp),
)

@Composable
private fun IconCircle(icon: ImageVector, bg: Color, fg: Color, size: androidx.compose.ui.unit.Dp) {
    Box(Modifier.size(size).clip(CircleShape).background(bg), contentAlignment = Alignment.Center) {
        Icon(icon, null, tint = fg, modifier = Modifier.size(size * 0.5f))
    }
}

// ------------------------------------------------------------------ Settings

@OptIn(ExperimentalMaterial3Api::class)
@Composable
fun SettingsScreen(s: UiState, a: Actions, version: String) {
    var editCode by remember { mutableStateOf(false) }
    var editName by remember { mutableStateOf(false) }
    val scroll = TopAppBarDefaults.exitUntilCollapsedScrollBehavior()
    Scaffold(
        modifier = Modifier.nestedScroll(scroll.nestedScrollConnection),
        topBar = {
            LargeTopAppBar(
                title = { Text("Settings") },
                navigationIcon = { IconButton(onClick = a.back) { Icon(Icons.AutoMirrored.Rounded.ArrowBack, "Back") } },
                scrollBehavior = scroll,
            )
        },
    ) { pad ->
        Column(Modifier.padding(pad).fillMaxSize().verticalScroll(rememberScrollState()).padding(bottom = 24.dp)) {
            Group("Devices")
            Setting(Icons.Rounded.Key, "Pair code", s.code.ifEmpty { "Not set" }, onClick = { editCode = true })
            Setting(Icons.Rounded.Smartphone, "This phone's name", s.phoneName, onClick = { editName = true })

            Group("Switching")
            Setting(Icons.Rounded.AutoMode, "Switch automatically", "When this phone starts playing or a call comes in", onClick = { a.setAuto(!s.auto) }) {
                Switch(checked = s.auto, onCheckedChange = a.setAuto)
            }
            if (a.addTile != null) Setting(Icons.Rounded.Dashboard, "Add Quick Settings tile", "One tap to bring your headphones here", onClick = a.addTile)

            Group("How your devices reach each other")
            // At least one way has to stay on, or the devices can't reach each other at all.
            val onCount = listOf(s.useWifi, s.useBluetooth, s.useInternet).count { it }
            fun canSet(cur: Boolean, to: Boolean) = to || !cur || onCount > 1
            Setting(Icons.Rounded.Wifi, "Same Wi-Fi or network", "The fastest way, used whenever your devices share a network." +
                if (onCount == 1) " Keep at least one way on." else "",
                onClick = { if (canSet(s.useWifi, !s.useWifi)) a.setWifi(!s.useWifi) }) {
                Switch(checked = s.useWifi, onCheckedChange = { if (canSet(s.useWifi, it)) a.setWifi(it) })
            }
            Setting(Icons.Rounded.Bluetooth, "Bluetooth between your devices", "Nearby devices talk directly when there's no shared network. " +
                when (s.bluetoothState) { "On" -> "Working."; "Off" -> ""; "Send only" -> "This phone can send but not receive this way."; else -> s.bluetoothState + "." },
                onClick = { if (canSet(s.useBluetooth, !s.useBluetooth)) a.setBluetooth(!s.useBluetooth) }) {
                Switch(checked = s.useBluetooth, onCheckedChange = { if (canSet(s.useBluetooth, it)) a.setBluetooth(it) })
            }
            Setting(Icons.Rounded.Public, "Internet relay", "Reach your devices on any network or mobile data, end-to-end encrypted. " +
                when (s.internetState) { "Online" -> "Connected."; "Off" -> ""; "Connecting" -> "Connecting…"; "Limit" -> "The free relay's daily message limit is used up for now. Bluetooth and Wi-Fi keep working."; else -> "No internet right now." },
                onClick = { if (canSet(s.useInternet, !s.useInternet)) a.setInternet(!s.useInternet) }) {
                Switch(checked = s.useInternet, onCheckedChange = { if (canSet(s.useInternet, it)) a.setInternet(it) })
            }

            Group("System")
            Setting(
                Icons.Rounded.BatteryChargingFull, "Run in the background",
                if (s.backgroundAllowed) "Allowed" else "Needed so switching keeps working", onClick = a.allowBackground,
            )
            Setting(Icons.Rounded.Bluetooth, "Bluetooth settings", "Pair new headphones with this phone", onClick = a.bluetoothSettings) {
                Icon(Icons.AutoMirrored.Rounded.OpenInNew, null, tint = MaterialTheme.colorScheme.onSurfaceVariant)
            }
            Setting(Icons.Rounded.Info, "About BlueHop", "Version $version", onClick = null)
        }
    }

    if (editCode) TextDialog("Pair code", "Use the code shown in BlueHop's settings on your PC.", s.code, mono = true,
        valid = { Proto.normalize(it).length >= 6 }, onDismiss = { editCode = false }) { a.saveCode(it); editCode = false }
    if (editName) TextDialog("This phone's name", "How this phone appears on your other devices.", s.phoneName, mono = false,
        valid = { it.isNotBlank() }, onDismiss = { editName = false }) { a.saveName(it); editName = false }
}

@Composable
private fun Group(t: String) = Text(
    t, style = MaterialTheme.typography.titleSmall, color = MaterialTheme.colorScheme.primary,
    modifier = Modifier.padding(start = 72.dp, top = 24.dp, bottom = 8.dp),
)

@Composable
private fun Setting(icon: ImageVector, title: String, sub: String, onClick: (() -> Unit)?, trailing: (@Composable () -> Unit)? = null) {
    ListItem(
        modifier = if (onClick != null) Modifier.clickable(onClick = onClick) else Modifier,
        leadingContent = { Icon(icon, null, Modifier.padding(start = 8.dp, end = 8.dp)) },
        headlineContent = { Text(title) },
        supportingContent = { Text(sub) },
        trailingContent = trailing,
    )
}

@Composable
private fun TextDialog(title: String, text: String, initial: String, mono: Boolean, valid: (String) -> Boolean, onDismiss: () -> Unit, onSave: (String) -> Unit) {
    var v by remember { mutableStateOf(initial) }
    AlertDialog(
        onDismissRequest = onDismiss,
        title = { Text(title) },
        text = {
            Column(verticalArrangement = Arrangement.spacedBy(16.dp)) {
                Text(text)
                if (mono) CodeField(v) { v = it }
                else OutlinedTextField(v, { v = it }, singleLine = true, modifier = Modifier.fillMaxWidth())
            }
        },
        confirmButton = { TextButton(onClick = { onSave(v.trim()) }, enabled = valid(v)) { Text("Save", fontWeight = FontWeight.SemiBold) } },
        dismissButton = { TextButton(onClick = onDismiss) { Text("Cancel") } },
    )
}
