package com.molirain.molisync.transfer

import android.os.ParcelFileDescriptor
import com.molirain.molisync.security.KeyChainAdapter
import com.molirain.molisync.security.isCertificateFingerprint
import kotlinx.coroutines.CancellationException
import kotlinx.coroutines.Dispatchers
import kotlinx.coroutines.awaitCancellation
import kotlinx.coroutines.currentCoroutineContext
import kotlinx.coroutines.isActive
import kotlinx.coroutines.launch
import kotlinx.coroutines.withContext
import java.io.BufferedInputStream
import java.io.EOFException

/**
 * Orchestrates a full send:
 *   PFD -> reusable 1 MiB buffer -> BLAKE3 -> framed TLS/relay stream -> FILE_ACK
 *
 * File descriptors are opened by ShareActivity while its temporary URI grant is
 * valid and handed to the service. The engine reads those descriptors directly;
 * nothing is copied into app storage.
 */
class TransferEngine(
    private val context: android.content.Context,
    private val keyChain: KeyChainAdapter,
    private val connector: PeerConnector = PeerConnector(keyChain),
) {
    suspend fun run(
        request: TransferRequest,
        alias: String,
        descriptors: List<ParcelFileDescriptor>,
        listener: TransferListener,
    ): TransferSummary = withContext(Dispatchers.IO) {
        request.validate()
        if (descriptors.size != request.files.size) {
            throw TransferException("文件句柄数量与文件列表不一致")
        }

        val startedAt = System.nanoTime()
        val totalBytes = request.files.sumOf { it.size }
        var bytesSent = 0L
        var currentIndex = 0
        val completed = ArrayList<CompletedFile>(request.files.size)

        val session = openSession(request, alias)
        session.use {
            P2pProtocol.writeManifest(
                it.output,
                P2pManifest(
                    sessionId = requireNotNull(request.sessionId),
                    ticket = requireNotNull(request.ticket),
                    deviceId = request.selfDeviceId.orEmpty(),
                    deviceFingerprint = request.selfFingerprint.orEmpty()
                        .ifBlank { request.selfDeviceId.orEmpty().takeIf { id -> isCertificateFingerprint(id) }.orEmpty() },
                    deviceName = request.selfDeviceName.orEmpty(),
                    files = request.files.map { file ->
                        P2pFileMeta(name = file.name, size = file.size, mimeType = file.mimeType)
                    },
                ),
            )
            // Blocking socket writes/reads do not react to coroutine cancellation.
            // Closing the session from a sibling coroutine unblocks them when
            // the user cancels or Android 15's dataSync timeout fires.
            val closeOnCancellation = launch {
                try {
                    awaitCancellation()
                } finally {
                    session.close()
                }
            }

            val writer = DataPlaneFrameWriter(session.output)
            val sender = ChunkedFileSender()
            var waitingForAck = false

            try {
                request.files.forEachIndexed { index, file ->
                    currentIndex = index
                    val descriptor = descriptors[index]
                    val statSize = descriptor.statSize
                    if (statSize >= 0 && statSize != file.size) {
                        throw TransferException("${file.name} 的大小在分享后发生变化")
                    }

                    ParcelFileDescriptor.AutoCloseInputStream(descriptor).use { stream ->
                        val completedFile = sender.send(
                            input = stream,
                            file = file,
                            fileIndex = index,
                            fileCount = request.files.size,
                            writer = writer,
                            totalBytes = totalBytes,
                            bytesSentBeforeFile = bytesSent,
                            listener = listener,
                        )
                        completed.add(completedFile)
                        bytesSent += completedFile.size
                    }
                }

                writer.flush()
                waitingForAck = true
                waitForFileAcks(session.input, request.files.size)
            } catch (cancellation: CancellationException) {
                if (!waitingForAck) {
                    runCatching { writer.writeAbort(currentIndex, "canceled") }
                    runCatching { writer.flush() }
                }
                throw cancellation
            } catch (failure: Throwable) {
                if (!waitingForAck) {
                    runCatching { writer.writeAbort(currentIndex, failure.message ?: "transfer failed") }
                    runCatching { writer.flush() }
                }
                if (!currentCoroutineContext().isActive) {
                    throw CancellationException("transfer canceled", failure)
                }
                throw failure
            } finally {
                closeOnCancellation.cancel()
            }
        }

        val elapsedMillis = (System.nanoTime() - startedAt) / 1_000_000
        TransferSummary(completed, totalBytes, elapsedMillis)
    }

    private fun waitForFileAcks(input: java.io.InputStream, fileCount: Int) {
        val reader = DataPlaneFrameReader(BufferedInputStream(input, 16 * 1024))
        val acknowledged = BooleanArray(fileCount)
        var remaining = fileCount
        while (remaining > 0) {
            val frame = try {
                reader.read()
            } catch (eof: EOFException) {
                throw TransferException("对端在确认接收完成前断开了连接", eof)
            }
            when (frame.type) {
                FrameType.FILE_ACK -> {
                    val idx = frame.fileIndex
                    if (idx !in 0 until fileCount) {
                        throw TransferException("对端返回了非法的文件确认索引")
                    }
                    if (!acknowledged[idx]) {
                        acknowledged[idx] = true
                        remaining--
                    }
                }

                FrameType.ABORT -> {
                    val reason = frame.payload.toString(Charsets.UTF_8)
                    throw TransferException(
                        if (reason.isBlank()) "对端中止了传输" else "对端中止了传输：$reason",
                    )
                }

                else -> throw TransferException("等待确认时收到未知帧类型 (${frame.type})")
            }
        }
    }

    /**
     * Tries every LAN/VPN candidate first; if none answers within the race
     * deadline the stream falls back to the server relay for the same session.
     */
    private suspend fun openSession(request: TransferRequest, alias: String): PeerSession {
        val direct: Exception? = if (request.endpoints.isEmpty() || !isCertificateFingerprint(request.pinFingerprint)) {
            null
        } else {
            try {
                return connector.connect(request, alias)
            } catch (failure: Exception) {
                failure
            }
        }
        val relayUrl = request.relayUrl
            ?: throw TransferException(direct?.message ?: "目标设备没有可用的 P2P 地址", direct)
        val serverUrl = request.serverUrl
            ?: throw TransferException("缺少服务器地址，无法回退中继", direct)
        val ticket = request.ticket
            ?: throw TransferException("缺少 P2P 会话票据", direct)
        return try {
            val streams = RelayTransport.connect(
                context = context,
                keyChain = keyChain,
                alias = alias,
                serverUrl = serverUrl,
                relayUrl = relayUrl,
                ticket = ticket,
            )
            PeerSession(streams, streams.input, streams.output)
        } catch (relay: Exception) {
            val prefix = direct?.message?.let { "$it；中继也失败：" } ?: "中继失败："
            throw TransferException(prefix + (relay.message ?: "未知错误"), relay)
        }
    }
}
