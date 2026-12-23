package com.molirain.molisync.data

import java.io.File

/** Lifecycle of an in-app Android APK update download. */
sealed interface UpdateDownloadState {
    data object Idle : UpdateDownloadState

    data class Downloading(
        val version: String,
        val downloadedBytes: Long,
        val totalBytes: Long,
    ) : UpdateDownloadState {
        val fraction: Float
            get() = if (totalBytes <= 0L) 0f else (downloadedBytes.toFloat() / totalBytes.toFloat()).coerceIn(0f, 1f)
    }

    data class ReadyToInstall(
        val version: String,
        val apkFile: File,
    ) : UpdateDownloadState

    data class Failed(
        val version: String,
        val message: String,
        val fallbackUrl: String,
    ) : UpdateDownloadState
}
