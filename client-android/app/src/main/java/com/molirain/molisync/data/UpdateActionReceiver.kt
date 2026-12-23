package com.molirain.molisync.data

import android.content.BroadcastReceiver
import android.content.Context
import android.content.Intent
import com.molirain.molisync.MoliSyncApp

/** Handles notification actions for in-app APK update downloads. */
class UpdateActionReceiver : BroadcastReceiver() {
    override fun onReceive(context: Context, intent: Intent?) {
        if (intent?.action == ACTION_CANCEL_DOWNLOAD) {
            (context.applicationContext as? MoliSyncApp)?.appUpdater?.cancelDownload()
        }
    }

    companion object {
        const val ACTION_CANCEL_DOWNLOAD = "com.molirain.molisync.action.CANCEL_UPDATE_DOWNLOAD"
    }
}
