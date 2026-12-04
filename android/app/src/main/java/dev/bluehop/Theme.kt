package dev.bluehop

import android.os.Build
import androidx.compose.foundation.isSystemInDarkTheme
import androidx.compose.material3.MaterialTheme
import androidx.compose.material3.darkColorScheme
import androidx.compose.material3.dynamicDarkColorScheme
import androidx.compose.material3.dynamicLightColorScheme
import androidx.compose.material3.lightColorScheme
import androidx.compose.runtime.Composable
import androidx.compose.ui.graphics.Color
import androidx.compose.ui.platform.LocalContext

// Fallback palette (Android 8–11) generated from the BlueHop blue, #0067C0.
private val Light = lightColorScheme(
    primary = Color(0xFF005FAF), onPrimary = Color.White,
    primaryContainer = Color(0xFFD4E3FF), onPrimaryContainer = Color(0xFF001C3A),
    secondaryContainer = Color(0xFFD7E3F8), onSecondaryContainer = Color(0xFF101C2B),
    surface = Color(0xFFF9F9FF), surfaceContainer = Color(0xFFEDEDF4), surfaceContainerHigh = Color(0xFFE7E8EE),
)
private val Dark = darkColorScheme(
    primary = Color(0xFFA5C8FF), onPrimary = Color(0xFF00315F),
    primaryContainer = Color(0xFF004786), onPrimaryContainer = Color(0xFFD4E3FF),
    secondaryContainer = Color(0xFF3B4858), onSecondaryContainer = Color(0xFFD7E3F8),
    surface = Color(0xFF111318), surfaceContainer = Color(0xFF1D2024), surfaceContainerHigh = Color(0xFF282A2F),
)

@Composable
fun BlueHopTheme(content: @Composable () -> Unit) {
    val dark = isSystemInDarkTheme()
    val ctx = LocalContext.current
    val scheme = when {
        Build.VERSION.SDK_INT >= 31 -> if (dark) dynamicDarkColorScheme(ctx) else dynamicLightColorScheme(ctx) // Material You
        dark -> Dark
        else -> Light
    }
    MaterialTheme(colorScheme = scheme, content = content)
}
