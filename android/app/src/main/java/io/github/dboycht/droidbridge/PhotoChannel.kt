package io.github.dboycht.droidbridge

import android.net.LocalServerSocket
import android.net.LocalSocket
import android.system.Os
import android.system.OsConstants
import java.io.ByteArrayOutputStream
import java.io.Closeable
import java.io.IOException
import java.util.concurrent.Executors
import kotlin.concurrent.thread

/** A single ADB forward, with a reader watching for cancellation during preview. */
internal class PhotoChannel(id: String, private val complete: (String) -> Unit) : Closeable {
    private val listener = LocalServerSocket("droidbridge.photo.v1.$id")
    private val writer = Executors.newSingleThreadExecutor()
    @Volatile private var peer: LocalSocket? = null
    @Volatile private var closed = false
    private val transfer = Any()
    private var sent = false

    fun start(ready: () -> Unit) {
        thread(name = "photo-receive") {
            try {
                while (!closed) {
                    val socket = listener.accept()
                    socket.use {
                        if (socket.peerCredentials.uid !in listOf(0, 2000)) return@use
                        peer = socket
                        if (closed) return@thread
                        socket.soTimeout = 150000
                        socket.outputStream.write("READY\n".toByteArray())
                        ready()
                        val reply = StringBuilder()
                        while (reply.length <= 128) {
                            val byte = socket.inputStream.read()
                            if (byte == -1) throw IOException()
                            if (byte == 10) {
                                val accepted = synchronized(transfer) { sent && reply.toString() == "OK" }
                                complete(if (accepted) "已复制到 Windows 剪贴板"
                                    else "电脑未确认写入剪贴板")
                                return@thread
                            }
                            reply.append(byte.toChar())
                        }
                        throw IOException()
                    }
                }
            } catch (_: IOException) {
                if (!closed) complete("照片连接已断开")
            }
        }
    }

    fun send(jpeg: ByteArrayOutputStream, awaitingReceipt: () -> Unit) {
        writer.execute {
            try {
                val socket = peer ?: throw IOException()
                socket.soTimeout = 30000
                val out = socket.outputStream
                out.write("JPEG ${jpeg.size()}\n".toByteArray())
                synchronized(transfer) {
                    jpeg.writeTo(out)
                    sent = true
                }
                awaitingReceipt()
            } catch (_: IOException) {
                complete("照片传输失败")
            }
        }
    }

    fun cancel(reason: String, done: () -> Unit) {
        writer.execute {
            try {
                peer?.outputStream?.write("$reason\n".toByteArray())
            } catch (_: IOException) {
                // The desktop may already have cancelled the request.
            } finally {
                done()
            }
        }
    }

    override fun close() {
        if (closed) return
        closed = true
        runCatching { Os.shutdown(listener.fileDescriptor, OsConstants.SHUT_RDWR) }
        runCatching { listener.close() }
        peer?.let {
            runCatching { it.shutdownInput() }
            runCatching { it.shutdownOutput() }
            runCatching { it.close() }
        }
        writer.shutdownNow()
    }
}
