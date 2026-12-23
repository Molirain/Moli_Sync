package com.molirain.molisync.ui

import android.content.Context
import android.content.Intent
import android.net.Uri
import androidx.compose.foundation.layout.Arrangement
import androidx.compose.foundation.layout.Column
import androidx.compose.foundation.layout.Row
import androidx.compose.foundation.layout.Spacer
import androidx.compose.foundation.layout.fillMaxWidth
import androidx.compose.foundation.layout.size
import androidx.compose.foundation.layout.width
import androidx.compose.material3.AlertDialog
import androidx.compose.material3.CircularProgressIndicator
import androidx.compose.material3.LinearProgressIndicator
import androidx.compose.material3.MaterialTheme
import androidx.compose.material3.Text
import androidx.compose.material3.TextButton
import androidx.compose.runtime.Composable
import androidx.compose.ui.Alignment
import androidx.compose.ui.Modifier
import androidx.compose.ui.text.style.TextOverflow
import androidx.compose.ui.unit.dp
import com.molirain.molisync.BuildConfig
import com.molirain.molisync.data.AppUpdate
import com.molirain.molisync.data.UpdateCheckState
import com.molirain.molisync.data.UpdateDownloadState
import com.molirain.molisync.transfer.TransferNotifications
import java.io.File

/** Opens an https link in the browser; other schemes are ignored. */
internal fun openExternalUrl(context: Context, url: String) {
    val parsed = runCatching { Uri.parse(url) }.getOrNull() ?: return
    if (!parsed.scheme.equals("https", ignoreCase = true)) {
        return
    }
    val intent = Intent(Intent.ACTION_VIEW, parsed).apply {
        addFlags(Intent.FLAG_ACTIVITY_NEW_TASK)
    }
    runCatching { context.startActivity(intent) }
}

/**
 * Update prompt rendered by the root screen. Supports click-to-download with
 * live progress mirrored in the notification bar, SHA-256 verification, and
 * one-tap handoff to the Android package installer.
 */
@Composable
fun AppUpdateDialog(
    update: AppUpdate,
    downloadState: UpdateDownloadState,
    onDismiss: () -> Unit,
    onStartDownload: () -> Unit,
    onCancelDownload: () -> Unit,
    onInstall: (File) -> Unit,
    onOpenBrowser: () -> Unit,
) {
    val activeDownloading = downloadState as? UpdateDownloadState.Downloading
    val activeReady = (downloadState as? UpdateDownloadState.ReadyToInstall)
        ?.takeIf { it.version == update.version }
    val activeFailed = (downloadState as? UpdateDownloadState.Failed)
        ?.takeIf { it.version == update.version }
    val hasDirectAsset = !update.downloadUrl.isNullOrBlank()

    AlertDialog(
        onDismissRequest = {
            if (activeDownloading == null) {
                onDismiss()
            }
        },
        title = {
            Text(
                when {
                    activeReady != null -> "新版本 ${update.version} 已就绪"
                    activeDownloading != null -> "正在下载 ${update.version}"
                    else -> "发现新版本 ${update.version}"
                },
            )
        },
        text = {
            Column(verticalArrangement = Arrangement.spacedBy(8.dp)) {
                val sizeLabel = if (update.assetSize > 0L) {
                    " · ${TransferNotifications.formatBytes(update.assetSize)}"
                } else {
                    ""
                }
                Text(
                    "当前版本 ${BuildConfig.VERSION_NAME}$sizeLabel",
                    style = MaterialTheme.typography.bodySmall,
                    color = MaterialTheme.colorScheme.onSurfaceVariant,
                )

                when {
                    activeDownloading != null -> {
                        if (activeDownloading.totalBytes > 0L) {
                            LinearProgressIndicator(
                                progress = { activeDownloading.fraction },
                                modifier = Modifier.fillMaxWidth(),
                            )
                            val percent = (activeDownloading.fraction * 100f).toInt().coerceIn(0, 100)
                            Text(
                                "$percent% · ${TransferNotifications.formatBytes(activeDownloading.downloadedBytes)} / " +
                                    TransferNotifications.formatBytes(activeDownloading.totalBytes),
                                style = MaterialTheme.typography.bodySmall,
                            )
                        } else {
                            LinearProgressIndicator(modifier = Modifier.fillMaxWidth())
                            Text(
                                "已下载 ${TransferNotifications.formatBytes(activeDownloading.downloadedBytes)}",
                                style = MaterialTheme.typography.bodySmall,
                            )
                        }
                        Text(
                            "通知栏同步显示进度，切到后台也能继续下载。",
                            style = MaterialTheme.typography.labelSmall,
                            color = MaterialTheme.colorScheme.onSurfaceVariant,
                        )
                    }

                    activeReady != null -> {
                        Text(
                            "安装包已下载并校验完成。点击「立即安装」即可直接升级；通知栏也会保留快捷安装入口。",
                            style = MaterialTheme.typography.bodySmall,
                        )
                    }

                    activeFailed != null -> {
                        Text(
                            "下载失败：${activeFailed.message}",
                            style = MaterialTheme.typography.bodySmall,
                            color = MaterialTheme.colorScheme.error,
                        )
                    }

                    else -> {
                        update.notes?.let { notes ->
                            Text(
                                notes.take(400),
                                style = MaterialTheme.typography.bodySmall,
                                maxLines = 8,
                                overflow = TextOverflow.Ellipsis,
                            )
                        }
                    }
                }
            }
        },
        confirmButton = {
            when {
                activeReady != null -> {
                    TextButton(onClick = { onInstall(activeReady.apkFile) }) {
                        Text("立即安装")
                    }
                }

                activeDownloading != null -> {
                    TextButton(onClick = onDismiss) {
                        Text("后台下载")
                    }
                }

                activeFailed != null -> {
                    Row {
                        TextButton(onClick = onOpenBrowser) { Text("浏览器打开") }
                        TextButton(onClick = onStartDownload) { Text("重试") }
                    }
                }

                hasDirectAsset -> {
                    TextButton(onClick = onStartDownload) { Text("立即下载") }
                }

                else -> {
                    TextButton(onClick = onOpenBrowser) { Text("前往下载") }
                }
            }
        },
        dismissButton = {
            when {
                activeDownloading != null -> {
                    TextButton(onClick = onCancelDownload) { Text("取消下载") }
                }

                activeReady != null -> {
                    TextButton(onClick = onDismiss) { Text("稍后") }
                }

                activeFailed != null -> {
                    TextButton(onClick = onDismiss) { Text("关闭") }
                }

                hasDirectAsset -> {
                    Row {
                        TextButton(onClick = onOpenBrowser) { Text("浏览器") }
                        TextButton(onClick = onDismiss) { Text("稍后") }
                    }
                }

                else -> {
                    TextButton(onClick = onDismiss) { Text("稍后") }
                }
            }
        },
    )
}

/** One-line result of the last release lookup. */
@Composable
fun UpdateStatusLine(state: UpdateCheckState, modifier: Modifier = Modifier) {
    val (message, isError) = when (state) {
        UpdateCheckState.Idle -> return
        UpdateCheckState.Checking -> "正在检查更新…" to false
        is UpdateCheckState.UpToDate -> "已是最新版本 ${state.version}" to false
        is UpdateCheckState.Available -> "发现新版本 ${state.update.version}" to false
        is UpdateCheckState.Failed -> "检查失败：${state.message}" to true
    }
    Row(
        modifier = modifier,
        verticalAlignment = Alignment.CenterVertically,
        horizontalArrangement = Arrangement.spacedBy(6.dp),
    ) {
        if (state == UpdateCheckState.Checking) {
            CircularProgressIndicator(
                strokeWidth = 2.dp,
                color = MaterialTheme.colorScheme.primary,
                modifier = Modifier.size(14.dp),
            )
        }
        Spacer(Modifier.width(0.dp))
        Text(
            message,
            style = MaterialTheme.typography.labelSmall,
            color = if (isError) {
                MaterialTheme.colorScheme.error
            } else {
                MaterialTheme.colorScheme.onSurfaceVariant
            },
        )
    }
}
