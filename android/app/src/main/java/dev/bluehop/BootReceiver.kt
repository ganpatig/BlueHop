package dev.bluehop

import android.content.BroadcastReceiver
import android.content.Context
import android.content.Intent

class BootReceiver : BroadcastReceiver() {
    override fun onReceive(c: Context, i: Intent) {
        if (HopService.prefs(c).getString("code", "").isNullOrEmpty()) return // not set up yet
        HopService.start(c)
    }
}
