package com.molirain.molisync.transfer

import android.content.Context
import com.molirain.molisync.security.KeyChainAdapter
import com.molirain.molisync.security.MtlsClient
import com.molirain.molisync.security.MtlsClientFactory
import okhttp3.HttpUrl.Companion.toHttpUrl
import okhttp3.Request
import okhttp3.Response
import okhttp3.WebSocket
import okhttp3.WebSocketListener
import okio.ByteString
import okio.ByteString.Companion.toByteString
import java.io.IOException
import java.io.InputStream
import java.io.OutputStream
import java.util.concurrent.CountDownLatch
import java.util.concurrent.LinkedBlockingQueue
import java.util.concurrent.TimeUnit
import java.util.concurrent.atomic.AtomicBoolean
import java.util.concurrent.atomic.AtomicReference

/**
 * Opens a relayed data stream through the MoliSync server over WebSocket when
 * no direct LAN or VPN path works. Using a standard WebSocket upgrade allows
 * full-duplex relay streams to pass through Nginx, Caddy and other HTTP/1.1
 * reverse proxies identically to /api/v1/ws.
 */
object RelayTransport {

    class Streams(
        private val mtls: MtlsClient,
        private val webSocket: WebSocket,
        private val inputAdapter: WebSocketInputStream,
        private val outputAdapter: WebSocketOutputStream,
    ) : AutoCloseable {
        val input: InputStream
            get() = inputAdapter

        val output: OutputStream
            get() = outputAdapter

        private val closed = AtomicBoolean(false)

        override fun close() {
            if (!closed.compareAndSet(false, true)) {
                return
            }
            inputAdapter.markClosed()
            outputAdapter.markClosed()
            runCatching { webSocket.close(1000, "") }
            runCatching { mtls.client.dispatcher.executorService.shutdown() }
            runCatching { mtls.client.connectionPool.evictAll() }
        }
    }

    fun connect(
        context: Context,
        keyChain: KeyChainAdapter,
        alias: String,
        serverUrl: String,
        relayUrl: String,
        ticket: String,
    ): Streams {
        val url = resolveRelayUrl(serverUrl, relayUrl)
        val mtls = MtlsClientFactory.create(context, keyChain, alias)
        val inputAdapter = WebSocketInputStream()
        val opened = CountDownLatch(1)
        val openError = AtomicReference<Throwable?>()
        val openSucceeded = AtomicBoolean(false)

        val listener = object : WebSocketListener() {
            override fun onOpen(webSocket: WebSocket, response: Response) {
                openSucceeded.set(true)
                opened.countDown()
            }

            override fun onMessage(webSocket: WebSocket, bytes: ByteString) {
                inputAdapter.offerData(bytes.toByteArray())
            }

            override fun onMessage(webSocket: WebSocket, text: String) {
                inputAdapter.offerFailure(IOException("relay received unexpected text frame"))
                webSocket.close(1003, "binary only")
            }

            override fun onClosing(webSocket: WebSocket, code: Int, reason: String) {
                inputAdapter.offerEof()
                webSocket.close(code, reason)
            }

            override fun onClosed(webSocket: WebSocket, code: Int, reason: String) {
                inputAdapter.offerEof()
            }

            override fun onFailure(webSocket: WebSocket, t: Throwable, response: Response?) {
                val detail = if (response != null) {
                    TransferException("中继不可用（HTTP ${response.code}）", t)
                } else {
                    TransferException("中继连接失败：${t.message ?: "网络错误"}", t)
                }
                openError.compareAndSet(null, detail)
                inputAdapter.offerFailure(detail)
                opened.countDown()
            }
        }

        val request = Request.Builder()
            .url(url)
            .header("X-Session-Ticket", ticket)
            .header("User-Agent", "MoliSync-Android")
            .build()

        val webSocket = mtls.client.newWebSocket(request, listener)
        val latched = try {
            opened.await(RELAY_TIMEOUT_MS, TimeUnit.MILLISECONDS)
        } catch (interrupted: InterruptedException) {
            Thread.currentThread().interrupt()
            false
        }

        if (!latched || !openSucceeded.get()) {
            runCatching { webSocket.cancel() }
            runCatching { mtls.client.dispatcher.executorService.shutdown() }
            runCatching { mtls.client.connectionPool.evictAll() }
            val failure = openError.get()
            if (failure is TransferException) {
                throw failure
            }
            throw TransferException(
                if (!latched) "连接服务端中继超时" else (failure?.message ?: "无法建立服务端中继"),
                failure,
            )
        }

        val outputAdapter = WebSocketOutputStream(webSocket)
        return Streams(mtls, webSocket, inputAdapter, outputAdapter)
    }

    internal fun resolveRelayUrl(serverUrl: String, relayUrl: String): okhttp3.HttpUrl {
        val trimmed = relayUrl.trim()
        val normalizedAbsolute = when {
            trimmed.startsWith("wss://", ignoreCase = true) -> "https://" + trimmed.substring(6)
            trimmed.startsWith("ws://", ignoreCase = true) -> "http://" + trimmed.substring(5)
            trimmed.startsWith("https://", ignoreCase = true) ||
                trimmed.startsWith("http://", ignoreCase = true) -> trimmed
            else -> null
        }
        if (normalizedAbsolute != null) {
            return normalizedAbsolute.toHttpUrl()
        }
        val base = runCatching { serverUrl.toHttpUrl() }.getOrElse {
            throw TransferException("服务器地址无效，无法建立中继")
        }
        val builder = base.newBuilder()
        trimmed.trimStart('/').split('/').filter { it.isNotEmpty() }.forEach { segment ->
            builder.addPathSegment(segment)
        }
        return builder.build()
    }

    class WebSocketInputStream : InputStream() {
        private sealed interface Event {
            class Data(val bytes: ByteArray) : Event
            data object Eof : Event
            class Failure(val error: Throwable) : Event
        }

        private val queue = LinkedBlockingQueue<Event>()
        private val closed = AtomicBoolean(false)
        private var current: ByteArray? = null
        private var position: Int = 0
        private var finished = false

        fun offerData(bytes: ByteArray) {
            if (!closed.get() && bytes.isNotEmpty()) {
                queue.offer(Event.Data(bytes))
            }
        }

        fun offerEof() {
            queue.offer(Event.Eof)
        }

        fun offerFailure(error: Throwable) {
            queue.offer(Event.Failure(error))
        }

        fun markClosed() {
            if (closed.compareAndSet(false, true)) {
                queue.offer(Event.Eof)
            }
        }

        override fun read(): Int {
            val single = ByteArray(1)
            val count = read(single, 0, 1)
            return if (count < 0) -1 else (single[0].toInt() and 0xFF)
        }

        override fun read(b: ByteArray, off: Int, len: Int): Int {
            if (len == 0) {
                return 0
            }
            while (true) {
                val active = current
                if (active != null && position < active.size) {
                    val count = minOf(len, active.size - position)
                    System.arraycopy(active, position, b, off, count)
                    position += count
                    if (position >= active.size) {
                        current = null
                        position = 0
                    }
                    return count
                }
                if (finished) {
                    return -1
                }

                val event = try {
                    queue.take()
                } catch (interrupted: InterruptedException) {
                    Thread.currentThread().interrupt()
                    throw IOException("中继读取被中断", interrupted)
                }

                when (event) {
                    is Event.Data -> {
                        current = event.bytes
                        position = 0
                    }

                    Event.Eof -> {
                        finished = true
                        return -1
                    }

                    is Event.Failure -> {
                        finished = true
                        if (closed.get()) {
                            return -1
                        }
                        throw IOException(event.error.message ?: "中继连接异常断开", event.error)
                    }
                }
            }
        }

        override fun close() {
            markClosed()
        }
    }

    class WebSocketOutputStream(private val webSocket: WebSocket) : OutputStream() {
        private val closed = AtomicBoolean(false)

        fun markClosed() {
            closed.set(true)
        }

        override fun write(b: Int) {
            write(byteArrayOf(b.toByte()), 0, 1)
        }

        override fun write(b: ByteArray, off: Int, len: Int) {
            if (len == 0) {
                return
            }
            if (closed.get()) {
                throw IOException("中继输出流已关闭")
            }

            var offset = off
            var remaining = len
            while (remaining > 0) {
                // Backpressure so streaming large files never exhausts heap memory.
                while (webSocket.queueSize() > MAX_OUTBOUND_QUEUE_BYTES) {
                    if (closed.get()) {
                        throw IOException("中继输出流已关闭")
                    }
                    try {
                        Thread.sleep(5)
                    } catch (interrupted: InterruptedException) {
                        Thread.currentThread().interrupt()
                        throw IOException("中继发送被中断", interrupted)
                    }
                }

                val chunkLen = minOf(WRITE_CHUNK_BYTES, remaining)
                val frame = b.toByteString(offset, chunkLen)
                if (!webSocket.send(frame)) {
                    throw IOException("中继连接已关闭，无法继续发送")
                }
                offset += chunkLen
                remaining -= chunkLen
            }
        }

        override fun flush() {
            // OkHttp WebSocket dispatches queued frames asynchronously.
        }

        override fun close() {
            markClosed()
        }
    }

    private const val RELAY_TIMEOUT_MS = 20_000L
    private const val WRITE_CHUNK_BYTES = 64 * 1024
    private const val MAX_OUTBOUND_QUEUE_BYTES = 4L * 1024L * 1024L
}
