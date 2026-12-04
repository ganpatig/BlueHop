package dev.bluehop

import android.content.ComponentName
import android.content.Context
import android.service.quicksettings.Tile
import android.service.quicksettings.TileService

/** Quick Settings tile: tap to bring the headphones to this phone. */
class HopTile : TileService() {
    override fun onStartListening() = update()

    override fun onClick() {
        HopService.start(this, HopService.ACTION_REQUEST)
        update()
    }

    private fun update() {
        val t = qsTile ?: return
        val h = HopService.instance?.selected()
        t.label = "Headphones here"
        t.state = if (h?.connected == true) Tile.STATE_ACTIVE else Tile.STATE_INACTIVE
        if (android.os.Build.VERSION.SDK_INT >= 29) t.subtitle = HopService.instance?.status?.substringAfter(": ") ?: "Tap to move"
        t.updateTile()
    }

    companion object {
        fun refresh(c: Context) = runCatching { requestListeningState(c, ComponentName(c, HopTile::class.java)) }
    }
}
