package com.molirain.molisync.data

import android.annotation.SuppressLint
import android.app.Notification
import android.app.NotificationChannel
import android.app.NotificationManager
import android.app.PendingIntent
import android.content.Context
import android.content.Intent
import androidx.core.app.NotificationCompat
import androidx.core.app.NotificationManagerCompat
import com.molirain.molisync.MainActivity
import com.molirain.molisync.R
import com.molirain.molisync.transfer.TransferNotifications

/**
 * Notification bar progress & persistent "tap to install" entry for Android
 * in-app APK updates. Keeping the ready notification visible ensures users can
 * always jump straight back into installation even after visiting Android's
 * "Install unknown apps" permission screen or switching away from the app.
 */
object UpdateNotifications {
    const val CHANNEL_ID = "molisync_updates"
    const val NOTIFICATION_ID = 4102

    fun createChannel(context: Context) {
        val manager = context.getSystemService(NotificationManager::class.java)
        val channel = NotificationChannel(
            CHANNEL_ID,
            context.getString(R.string.notification_channel_updates),
            NotificationManager.IMPORTANCE_LOW,
        ).apply {
            description = context.getString(R.string.notification_channel_updates_description)
            setShowBadge(false)
            setSound(null, null)
            enableVibration(false)
        }
        manager.createNotificationChannel(channel)
    }

    fun downloading(
        context: Context,
        version: String,
        downloadedBytes: Long,
        totalBytes: Long,
    ): Notification {
        val indeterminate = totalBytes <= 0L
        val percent = if (indeterminate) 0 else ((downloadedBytes * 100L) / totalBytes).toInt().coerceIn(0, 100)
        val text = if (indeterminate) {
            "已下载 ${TransferNotifications.formatBytes(downloadedBytes)}"
        } else {
            "$percent% · ${TransferNotifications.formatBytes(downloadedBytes)} / " +
                TransferNotifications.formatBytes(totalBytes)
        }

        val openAppIntent = PendingIntent.getActivity(
            context,
            20,
            Intent(context, MainActivity::class.java).apply {
                flags = Intent.FLAG_ACTIVITY_NEW_TASK or Intent.FLAG_ACTIVITY_SINGLE_TOP or Intent.FLAG_ACTIVITY_CLEAR_TOP
            },
            PendingIntent.FLAG_UPDATE_CURRENT or PendingIntent.FLAG_IMMUTABLE,
        )
        val cancelIntent = PendingIntent.getBroadcast(
            context,
            21,
            Intent(context, UpdateActionReceiver::class.java).setAction(UpdateActionReceiver.ACTION_CANCEL_DOWNLOAD),
            PendingIntent.FLAG_UPDATE_CURRENT or PendingIntent.FLAG_IMMUTABLE,
        )

        return NotificationCompat.Builder(context, CHANNEL_ID)
            .setSmallIcon(R.drawable.ic_notification)
            .setContentTitle("正在下载 MoliSync $version")
            .setContentText(text)
            .setContentIntent(openAppIntent)
            .setCategory(NotificationCompat.CATEGORY_PROGRESS)
            .setVisibility(NotificationCompat.VISIBILITY_PUBLIC)
            .setOnlyAlertOnce(true)
            .setOngoing(true)
            .setProgress(100, percent, indeterminate)
            .setColor(0xFF2E6B5A.toInt())
            .addAction(R.drawable.ic_notification, "取消", cancelIntent)
            .build()
    }

    fun readyToInstall(
        context: Context,
        version: String,
        apkPath: String,
    ): Notification {
        val installIntent = Intent(context, MainActivity::class.java).apply {
            action = MainActivity.ACTION_INSTALL_UPDATE
            putExtra(MainActivity.EXTRA_INSTALL_APK_PATH, apkPath)
            putExtra(MainActivity.EXTRA_INSTALL_APK_VERSION, version)
            flags = Intent.FLAG_ACTIVITY_NEW_TASK or Intent.FLAG_ACTIVITY_SINGLE_TOP or Intent.FLAG_ACTIVITY_CLEAR_TOP
        }
        val pendingInstall = PendingIntent.getActivity(
            context,
            22,
            installIntent,
            PendingIntent.FLAG_UPDATE_CURRENT or PendingIntent.FLAG_IMMUTABLE,
        )

        return NotificationCompat.Builder(context, CHANNEL_ID)
            .setSmallIcon(R.drawable.ic_notification)
            .setContentTitle("MoliSync $version 已下载完成")
            .setContentText("点击此处立即安装更新")
            .setContentIntent(pendingInstall)
            .setCategory(NotificationCompat.CATEGORY_STATUS)
            .setVisibility(NotificationCompat.VISIBILITY_PUBLIC)
            .setOngoing(false)
            // Keep visible even after tapping so returning from system settings
            // still leaves a direct tap-to-install entry in the shade.
            .setAutoCancel(false)
            .setProgress(0, 0, false)
            .setColor(0xFF2E6B5A.toInt())
            .addAction(R.drawable.ic_notification, "立即安装", pendingInstall)
            .build()
    }

    fun failed(context: Context, version: String, reason: String): Notification {
        val openAppIntent = PendingIntent.getActivity(
            context,
            23,
            Intent(context, MainActivity::class.java).apply {
                flags = Intent.FLAG_ACTIVITY_NEW_TASK or Intent.FLAG_ACTIVITY_SINGLE_TOP or Intent.FLAG_ACTIVITY_CLEAR_TOP
            },
            PendingIntent.FLAG_UPDATE_CURRENT or PendingIntent.FLAG_IMMUTABLE,
        )

        return NotificationCompat.Builder(context, CHANNEL_ID)
            .setSmallIcon(R.drawable.ic_notification)
            .setContentTitle("MoliSync $version 下载失败")
            .setContentText(reason)
            .setStyle(NotificationCompat.BigTextStyle().bigText(reason))
            .setContentIntent(openAppIntent)
            .setOngoing(false)
            .setAutoCancel(true)
            .setProgress(0, 0, false)
            .setColor(0xFF2E6B5A.toInt())
            .build()
    }

    @SuppressLint("MissingPermission")
    fun notify(context: Context, notification: Notification) {
        try {
            NotificationManagerCompat.from(context).notify(NOTIFICATION_ID, notification)
        } catch (_: SecurityException) {
            // POST_NOTIFICATIONS denied; the in-app dialog still shows progress.
        }
    }

    fun cancel(context: Context) {
        NotificationManagerCompat.from(context).cancel(NOTIFICATION_ID)
    }
}
