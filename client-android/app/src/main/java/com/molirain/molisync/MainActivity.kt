package com.molirain.molisync

import android.Manifest
import android.content.Intent
import android.content.pm.PackageManager
import android.os.Build
import android.os.Bundle
import android.widget.Toast
import androidx.activity.ComponentActivity
import androidx.activity.compose.rememberLauncherForActivityResult
import androidx.activity.compose.setContent
import androidx.activity.enableEdgeToEdge
import androidx.activity.result.contract.ActivityResultContracts
import androidx.compose.runtime.Composable
import androidx.compose.runtime.LaunchedEffect
import androidx.compose.runtime.getValue
import androidx.compose.runtime.mutableStateOf
import androidx.compose.runtime.remember
import androidx.compose.runtime.saveable.rememberSaveable
import androidx.compose.runtime.setValue
import androidx.compose.ui.platform.LocalContext
import androidx.core.content.ContextCompat
import androidx.lifecycle.compose.collectAsStateWithLifecycle
import com.molirain.molisync.data.UpdateDownloadState
import com.molirain.molisync.ui.AppUpdateDialog
import com.molirain.molisync.ui.HomeScreen
import com.molirain.molisync.ui.SettingsScreen
import com.molirain.molisync.ui.SetupScreen
import com.molirain.molisync.ui.openExternalUrl
import com.molirain.molisync.ui.theme.MoliSyncTheme
import java.io.File

class MainActivity : ComponentActivity() {

    private val notificationInstallPath = mutableStateOf<String?>(null)

    override fun onCreate(savedInstanceState: Bundle?) {
        super.onCreate(savedInstanceState)
        enableEdgeToEdge()
        captureInstallIntent(intent)

        val app = application as MoliSyncApp
        setContent {
            MoliSyncTheme {
                RootScreen(
                    app = app,
                    notificationInstallPath = notificationInstallPath.value,
                    onConsumeNotificationInstall = { notificationInstallPath.value = null },
                )
            }
        }
    }

    override fun onNewIntent(intent: Intent) {
        super.onNewIntent(intent)
        setIntent(intent)
        captureInstallIntent(intent)
    }

    private fun captureInstallIntent(intent: Intent?) {
        if (intent?.action != ACTION_INSTALL_UPDATE) {
            return
        }
        val path = intent.getStringExtra(EXTRA_INSTALL_APK_PATH)
        if (!path.isNullOrBlank()) {
            notificationInstallPath.value = path
        }
    }

    companion object {
        const val ACTION_INSTALL_UPDATE = "com.molirain.molisync.action.INSTALL_UPDATE"
        const val EXTRA_INSTALL_APK_PATH = "com.molirain.molisync.extra.INSTALL_APK_PATH"
        const val EXTRA_INSTALL_APK_VERSION = "com.molirain.molisync.extra.INSTALL_APK_VERSION"
    }
}

@Composable
private fun RootScreen(
    app: MoliSyncApp,
    notificationInstallPath: String?,
    onConsumeNotificationInstall: () -> Unit,
) {
    val context = LocalContext.current
    var configured by rememberSaveable { mutableStateOf(app.settings.isConfigured) }
    var showSettings by rememberSaveable { mutableStateOf(false) }
    var waitingPermissionApk by remember { mutableStateOf<File?>(null) }
    var lastAutoPromptedVersion by rememberSaveable { mutableStateOf<String?>(null) }

    val notificationPermission = rememberLauncherForActivityResult(
        ActivityResultContracts.RequestPermission(),
    ) { }

    fun launchSystemInstaller(apkFile: File) {
        runCatching {
            context.startActivity(app.appUpdater.buildInstallIntent(context, apkFile))
        }.onFailure { failure ->
            Toast.makeText(
                context,
                "无法调起系统安装器：${failure.message ?: "请重试"}",
                Toast.LENGTH_LONG,
            ).show()
        }
    }

    val unknownSourcesLauncher = rememberLauncherForActivityResult(
        ActivityResultContracts.StartActivityForResult(),
    ) {
        val target = waitingPermissionApk
        waitingPermissionApk = null
        if (target == null || !target.exists()) {
            return@rememberLauncherForActivityResult
        }
        if (app.appUpdater.canInstallPackages(context)) {
            launchSystemInstaller(target)
        } else {
            Toast.makeText(
                context,
                "未开启「允许安装未知应用」，开启后可从通知栏点击安装",
                Toast.LENGTH_LONG,
            ).show()
        }
    }

    fun triggerInstall(apkFile: File) {
        if (!app.appUpdater.isSafeUpdateFile(apkFile)) {
            Toast.makeText(context, "安装包已过期或不存在，请重新检查更新", Toast.LENGTH_SHORT).show()
            return
        }
        if (!app.appUpdater.canInstallPackages(context)) {
            waitingPermissionApk = apkFile
            Toast.makeText(
                context,
                "请开启「允许来自此来源的应用」，返回后将自动安装",
                Toast.LENGTH_LONG,
            ).show()
            runCatching {
                unknownSourcesLauncher.launch(app.appUpdater.buildUnknownSourcesIntent(context))
            }.onFailure {
                waitingPermissionApk = null
                Toast.makeText(context, "无法打开安装权限设置，请在系统设置中授权后从通知栏安装", Toast.LENGTH_LONG).show()
            }
            return
        }
        launchSystemInstaller(apkFile)
    }

    LaunchedEffect(Unit) {
        app.startTransport()
        if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.TIRAMISU &&
            ContextCompat.checkSelfPermission(
                context,
                Manifest.permission.POST_NOTIFICATIONS,
            ) != PackageManager.PERMISSION_GRANTED
        ) {
            notificationPermission.launch(Manifest.permission.POST_NOTIFICATIONS)
        }
    }

    // Handle taps on the persistent "新版本已下载完成，点击安装" notification.
    LaunchedEffect(notificationInstallPath) {
        val path = notificationInstallPath ?: return@LaunchedEffect
        onConsumeNotificationInstall()
        triggerInstall(File(path))
    }

    val downloadState by app.appUpdater.state.collectAsStateWithLifecycle()

    // Automatically jump into installation the first time an active download finishes.
    LaunchedEffect(downloadState) {
        val ready = downloadState as? UpdateDownloadState.ReadyToInstall ?: return@LaunchedEffect
        if (lastAutoPromptedVersion != ready.version) {
            lastAutoPromptedVersion = ready.version
            triggerInstall(ready.apkFile)
        }
    }

    when {
        !configured -> SetupScreen(app) {
            configured = true
            showSettings = false
        }

        showSettings -> SettingsScreen(
            app = app,
            onBack = { showSettings = false },
            onInstallUpdate = { apkFile -> triggerInstall(apkFile) },
            onSignOut = {
                configured = false
                showSettings = false
            },
        )

        else -> HomeScreen(app, onSettings = { showSettings = true })
    }

    // The prompt lives at the root so a manual check from the settings page
    // shows it without navigating back.
    val pendingUpdate by app.pendingUpdate.collectAsStateWithLifecycle()
    pendingUpdate?.let { update ->
        AppUpdateDialog(
            update = update,
            downloadState = downloadState,
            onDismiss = {
                if (downloadState is UpdateDownloadState.Downloading) {
                    // Hide the dialog only; keep downloading with notification progress.
                    app.pendingUpdate.value = null
                } else {
                    app.dismissUpdate(update)
                }
            },
            onStartDownload = {
                lastAutoPromptedVersion = null
                app.appUpdater.startDownload(update)
            },
            onCancelDownload = {
                app.appUpdater.cancelDownload()
            },
            onInstall = { apkFile ->
                triggerInstall(apkFile)
            },
            onOpenBrowser = {
                openExternalUrl(context, update.url)
                app.dismissUpdate(update)
            },
        )
    }
}
