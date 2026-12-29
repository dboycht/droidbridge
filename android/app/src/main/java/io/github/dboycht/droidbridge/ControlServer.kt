package io.github.dboycht.droidbridge

import android.net.LocalServerSocket
import android.net.LocalSocket
import android.system.Os
import android.system.OsConstants
import java.io.Closeable
import java.io.IOException
import kotlin.concurrent.thread

internal class ControlServer(private val report: (State) -> Unit) : Closeable {
    enum class State { WAITING, CONNECTED, FAILED }

    private val listener = LocalServerSocket("droidbridge.control.v1")
    private var active: LocalSocket? = null
    @Volatile private var stopped = false

    fun start() {
        report(State.WAITING)
        thread(name = "control-accept") {
            try {
                while (!stopped) {
                    val client = listener.accept()
                    try {
                        val uid = client.peerCredentials.uid
                        if (uid != 2000 && uid != 0) {
                            client.close()
                        } else if (claim(client)) {
                            thread(name = "control-session") { serve(client) }
                        } else {
                            client.use {
                                it.soTimeout = 500
                                it.outputStream.write("{\"type\":\"error\",\"code\":\"busy\"}\n".toByteArray())
                            }
                        }
                    } catch (_: IOException) {
                        runCatching { client.close() }
                    }
                }
            } catch (_: IOException) {
                if (!stopped) {
                    close()
                    report(State.FAILED)
                }
            }
        }
    }

    @Synchronized private fun claim(client: LocalSocket): Boolean {
        if (stopped || active != null) return false
        active = client
        return true
    }

    private fun serve(client: LocalSocket) {
        try {
            client.use {
                ControlSession(it).run { report(State.CONNECTED) }
            }
        } catch (_: IOException) {
            // ADB disconnects and read timeouts both end just this session.
        } finally {
            synchronized(this) {
                active = null
                if (!stopped) report(State.WAITING)
            }
        }
    }

    @Synchronized override fun close() {
        if (stopped) return
        stopped = true
        // Wake blocking accept/read before releasing the descriptors.
        runCatching { Os.shutdown(listener.fileDescriptor, OsConstants.SHUT_RDWR) }
        runCatching { listener.close() }
        active?.let {
            runCatching { it.shutdownInput() }
            runCatching { it.shutdownOutput() }
        }
    }
}
