package com.molirain.molisync.data

import android.content.Context
import android.content.Intent
import android.net.Uri
import android.provider.Settings
import android.util.Log
import androidx.core.content.FileProvider
import kotlinx.coroutines.CancellationException
import kotlinx.coroutines.CoroutineScope
import kotlinx.coroutines.Dispatchers
import kotlinx.coroutines.Job
import kotlinx.coroutines.currentCoroutineContext
import kotlinx.coroutines.ensureActive
import kotlinx.coroutines.flow.MutableStateFlow
import kotlinx.coroutines.flow.StateFlow
import kotlinx.coroutines.flow.asStateFlow
import kotlinx.coroutines.isActive
import kotlinx.coroutines.launch
import okhttp3.Call
import okhttp3.HttpUrl
import okhttp3.HttpUrl.Companion.toHttpUrlOrNull
import okhttp3.OkHttpClient
import okhttp3.Request
import okhttp3.Response
import java.io.File
import java.io.FileInputStream
import java.io.FileOutputStream
import java.io.IOException
import java.security.MessageDigest
import java.util.concurrent.TimeUnit
import java.util.concurrent.atomic.AtomicLong

/**
 * Click-triggered in-app APK downloader & installer for Android.
 *
 * Uses a dedicated plain HTTPS OkHttpClient (no mTLS client certificate) and
 * rejects any redirect that downgrades away from HTTPS. Progress is mirrored
 * both to [state] (for the in-app dialog) and to [UpdateNotifications] (so the
 * user always keeps a persistent "tap to install" notification even if they
 * leave the app to grant "Install unknown apps").
 */
class AppUpdater(
    private val context: Context,
    private val scope: CoroutineScope,
    private val client: OkHttpClient = defaultDownloadClient(),
) {
    private val appContext = context.applicationContext
    private val updatesDir: File
        get() = File(appContext.cacheDir, UPDATES_DIR_NAME)

    private val _state = MutableStateFlow<UpdateDownloadState>(UpdateDownloadState.Idle)
    val state: StateFlow<UpdateDownloadState> = _state.asStateFlow()

    private val generation = AtomicLong(0L)

    @Volatile
    private var downloadJob: Job? = null

    @Volatile
    private var activeCall: Call? = null

    fun startDownload(update: AppUpdate) {
        val downloadUrl = update.downloadUrl
        if (downloadUrl.isNullOrBlank()) {
            _state.value = UpdateDownloadState.Failed(
                version = update.version,
                message = "该版本未提供直接安装包，请前往浏览器下载",
                fallbackUrl = update.url,
            )
            return
        }

        val current = _state.value
        if (current is UpdateDownloadState.Downloading && current.version == update.version && downloadJob?.isActive == true) {
            return
        }

        val gen = generation.incrementAndGet()
        activeCall?.cancel()
        activeCall = null
        downloadJob?.cancel()
        downloadJob = scope.launch(Dispatchers.IO) {
            runDownload(update, downloadUrl, gen)
        }
    }

    fun cancelDownload() {
        generation.incrementAndGet()
        activeCall?.cancel()
        activeCall = null
        downloadJob?.cancel()
        downloadJob = null
        UpdateNotifications.cancel(appContext)
        _state.value = UpdateDownloadState.Idle
    }

    fun resetIfFailed() {
        if (_state.value is UpdateDownloadState.Failed && downloadJob?.isActive != true) {
            _state.value = UpdateDownloadState.Idle
        }
    }

    /**
     * Deletes partial downloads and stale APKs whose version is already
     * installed (or older), and clears stale notifications on launch.
     */
    fun cleanupOldApks(currentVersion: String) {
        scope.launch(Dispatchers.IO) {
            val dir = updatesDir
            if (!dir.exists()) {
                return@launch
            }
            var hasNewerApk = false
            dir.listFiles()?.forEach { file ->
                if (file.name.endsWith(".part")) {
                    runCatching { file.delete() }
                    return@forEach
                }
                val match = APK_FILE_PATTERN.matchEntire(file.name)
                val version = match?.groupValues?.getOrNull(1)
                if (version == null || UpdateChecker.compareVersions(version, currentVersion) <= 0) {
                    runCatching { file.delete() }
                } else {
                    hasNewerApk = true
                }
            }
            if (!hasNewerApk) {
                UpdateNotifications.cancel(appContext)
            }
        }
    }

    fun canInstallPackages(context: Context): Boolean =
        context.packageManager.canRequestPackageInstalls()

    fun buildUnknownSourcesIntent(context: Context): Intent =
        Intent(
            Settings.ACTION_MANAGE_UNKNOWN_APP_SOURCES,
            Uri.parse("package:${context.packageName}"),
        )

    fun isSafeUpdateFile(file: File): Boolean {
        val canonicalDir = runCatching { updatesDir.canonicalPath }.getOrNull() ?: return false
        val canonicalFile = runCatching { file.canonicalPath }.getOrNull() ?: return false
        val prefix = if (canonicalDir.endsWith(File.separator)) canonicalDir else canonicalDir + File.separator
        return canonicalFile.startsWith(prefix) &&
            file.name.endsWith(".apk", ignoreCase = true) &&
            file.isFile
    }

    fun buildInstallIntent(context: Context, apkFile: File): Intent {
        require(isSafeUpdateFile(apkFile)) { "refusing to install file outside updates cache" }
        val uri = FileProvider.getUriForFile(
            context,
            "${context.packageName}.fileprovider",
            apkFile,
        )
        return Intent(Intent.ACTION_VIEW).apply {
            setDataAndType(uri, APK_MIME_TYPE)
            addFlags(Intent.FLAG_ACTIVITY_NEW_TASK or Intent.FLAG_GRANT_READ_URI_PERMISSION)
        }
    }

    private suspend fun runDownload(update: AppUpdate, downloadUrl: String, gen: Long) {
        val dir = updatesDir
        if (!dir.exists() && !dir.mkdirs()) {
            fail(update, "无法创建更新缓存目录", gen)
            return
        }

        val targetApk = File(dir, "MoliSync-Android-${update.version}.apk")
        val partFile = File(dir, "MoliSync-Android-${update.version}.apk.part")

        if (targetApk.isFile && verifyExistingApk(targetApk, update)) {
            onReady(update.version, targetApk, gen)
            return
        }

        try {
            val validated = validateDownloadUrl(downloadUrl)
            if (generation.get() != gen) {
                throw CancellationException("update download canceled")
            }
            _state.value = UpdateDownloadState.Downloading(update.version, 0L, update.assetSize)
            UpdateNotifications.notify(
                appContext,
                UpdateNotifications.downloading(appContext, update.version, 0L, update.assetSize),
            )

            executeFollowingHttpsRedirects(validated, gen).use { response ->
                val body = response.body ?: throw IOException("服务器返回空更新包")
                val contentLength = body.contentLength().takeIf { it > 0L } ?: update.assetSize
                if (contentLength > MAX_APK_BYTES) {
                    throw IOException("安装包大小超出允许上限")
                }

                val digest = MessageDigest.getInstance("SHA-256")
                var downloaded = 0L
                var lastReportMs = 0L

                FileOutputStream(partFile).use { output ->
                    body.byteStream().use { input ->
                        val buffer = ByteArray(COPY_BUFFER_BYTES)
                        while (true) {
                            currentCoroutineContext().ensureActive()
                            if (generation.get() != gen) {
                                throw CancellationException("update download canceled")
                            }
                            val read = input.read(buffer)
                            if (read < 0) break
                            if (read == 0) continue

                            downloaded += read
                            if (downloaded > MAX_APK_BYTES) {
                                throw IOException("安装包大小超出允许上限")
                            }
                            digest.update(buffer, 0, read)
                            output.write(buffer, 0, read)

                            val now = System.currentTimeMillis()
                            if (now - lastReportMs >= PROGRESS_INTERVAL_MS && generation.get() == gen) {
                                lastReportMs = now
                                _state.value = UpdateDownloadState.Downloading(
                                    update.version,
                                    downloaded,
                                    contentLength,
                                )
                                UpdateNotifications.notify(
                                    appContext,
                                    UpdateNotifications.downloading(
                                        appContext,
                                        update.version,
                                        downloaded,
                                        contentLength,
                                    ),
                                )
                            }
                        }
                    }
                    output.flush()
                }

                currentCoroutineContext().ensureActive()
                if (generation.get() != gen) {
                    throw CancellationException("update download canceled")
                }
                if (downloaded <= 0L) {
                    throw IOException("下载的安装包为空")
                }
                if (update.assetSize > 0L && downloaded != update.assetSize) {
                    throw IOException("安装包大小不完整（$downloaded/${update.assetSize} 字节）")
                }

                val actualSha256 = toHexLower(digest.digest())
                if (!update.sha256.isNullOrBlank() && !actualSha256.equals(update.sha256, ignoreCase = true)) {
                    throw IOException("安装包 SHA-256 校验失败，已自动丢弃")
                }

                if (targetApk.exists()) {
                    targetApk.delete()
                }
                if (!partFile.renameTo(targetApk)) {
                    partFile.copyTo(targetApk, overwrite = true)
                    partFile.delete()
                }

                onReady(update.version, targetApk, gen)
            }
        } catch (cancellation: CancellationException) {
            runCatching { partFile.delete() }
            if (generation.get() == gen) {
                UpdateNotifications.cancel(appContext)
                _state.value = UpdateDownloadState.Idle
            }
            throw cancellation
        } catch (failure: Exception) {
            runCatching { partFile.delete() }
            // Canceling activeCall unblocks socket reads with IOException; do not
            // overwrite Idle or a newer download's state with a stale error.
            if (!currentCoroutineContext().isActive || generation.get() != gen) {
                return
            }
            Log.w(TAG, "update download failed for ${update.version}", failure)
            fail(update, failure.message ?: "下载更新失败", gen)
        } finally {
            if (generation.get() == gen) {
                activeCall = null
            }
        }
    }

    private fun onReady(version: String, apkFile: File, gen: Long) {
        if (generation.get() != gen) {
            return
        }
        _state.value = UpdateDownloadState.ReadyToInstall(version, apkFile)
        UpdateNotifications.notify(
            appContext,
            UpdateNotifications.readyToInstall(appContext, version, apkFile.absolutePath),
        )
    }

    private fun fail(update: AppUpdate, reason: String, gen: Long) {
        if (generation.get() != gen) {
            return
        }
        _state.value = UpdateDownloadState.Failed(
            version = update.version,
            message = reason,
            fallbackUrl = update.url,
        )
        UpdateNotifications.notify(
            appContext,
            UpdateNotifications.failed(appContext, update.version, reason),
        )
    }

    private fun executeFollowingHttpsRedirects(initialUrl: HttpUrl, gen: Long): Response {
        var current = initialUrl
        for (hop in 0..MAX_REDIRECTS) {
            if (generation.get() != gen) {
                throw CancellationException("update download canceled")
            }
            val request = Request.Builder()
                .url(current)
                .header("User-Agent", "MoliSync-Android-Updater")
                .get()
                .build()
            val call = client.newCall(request)
            activeCall = call
            if (generation.get() != gen) {
                call.cancel()
                throw CancellationException("update download canceled")
            }
            val response = call.execute()
            if (response.code in REDIRECT_CODES) {
                val location = response.header("Location")
                response.close()
                if (location.isNullOrBlank()) {
                    throw IOException("下载重定向缺少目标地址")
                }
                val next = current.resolve(location) ?: throw IOException("下载重定向地址无效")
                if (!next.isHttps) {
                    throw IOException("拒绝降级到非 HTTPS 下载链接")
                }
                current = next
                continue
            }
            if (!response.isSuccessful) {
                val code = response.code
                response.close()
                throw IOException("下载失败（HTTP $code）")
            }
            return response
        }
        throw IOException("下载重定向次数过多")
    }

    private fun verifyExistingApk(file: File, update: AppUpdate): Boolean {
        if (file.length() <= 0L) {
            return false
        }
        if (update.assetSize > 0L && file.length() != update.assetSize) {
            return false
        }
        val expectedSha256 = update.sha256
        if (!expectedSha256.isNullOrBlank()) {
            val actual = runCatching { sha256OfFile(file) }.getOrNull() ?: return false
            if (!actual.equals(expectedSha256, ignoreCase = true)) {
                return false
            }
        }
        return true
    }

    private fun sha256OfFile(file: File): String {
        val digest = MessageDigest.getInstance("SHA-256")
        FileInputStream(file).use { input ->
            val buffer = ByteArray(COPY_BUFFER_BYTES)
            while (true) {
                val read = input.read(buffer)
                if (read < 0) break
                if (read > 0) {
                    digest.update(buffer, 0, read)
                }
            }
        }
        return toHexLower(digest.digest())
    }

    companion object {
        private const val TAG = "MoliSyncUpdater"
        private const val UPDATES_DIR_NAME = "updates"
        private const val APK_MIME_TYPE = "application/vnd.android.package-archive"
        private const val COPY_BUFFER_BYTES = 64 * 1024
        private const val PROGRESS_INTERVAL_MS = 250L
        private const val MAX_REDIRECTS = 5
        private const val MAX_APK_BYTES = 256L * 1024L * 1024L
        private val HEX_CHARS = "0123456789abcdef".toCharArray()

        private fun toHexLower(bytes: ByteArray): String {
            val out = CharArray(bytes.size * 2)
            for (i in bytes.indices) {
                val v = bytes[i].toInt() and 0xFF
                out[i * 2] = HEX_CHARS[v ushr 4]
                out[i * 2 + 1] = HEX_CHARS[v and 0x0F]
            }
            return String(out)
        }

        private val REDIRECT_CODES = setOf(301, 302, 303, 307, 308)
        private val APK_FILE_PATTERN = Regex("""^MoliSync-Android-([0-9]+\.[0-9]+\.[0-9]+)\.apk$""")
        private val ALLOWED_HOSTS = setOf(
            "github.com",
            "objects.githubusercontent.com",
            "release-assets.githubusercontent.com",
            "github-releases.githubusercontent.com",
        )

        internal fun validateDownloadUrl(raw: String): HttpUrl {
            val url = raw.trim().toHttpUrlOrNull()
                ?: throw IOException("安装包地址无效")
            if (!url.isHttps) {
                throw IOException("安装包地址必须使用 https://")
            }
            if (url.host.lowercase() !in ALLOWED_HOSTS) {
                throw IOException("不受信任的更新下载域名：${url.host}")
            }
            return url
        }

        private fun defaultDownloadClient(): OkHttpClient = OkHttpClient.Builder()
            .followRedirects(false)
            .followSslRedirects(false)
            .connectTimeout(15, TimeUnit.SECONDS)
            .readTimeout(60, TimeUnit.SECONDS)
            .retryOnConnectionFailure(true)
            .build()
    }
}
