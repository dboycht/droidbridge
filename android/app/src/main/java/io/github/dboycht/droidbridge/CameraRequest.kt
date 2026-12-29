package io.github.dboycht.droidbridge

import android.net.LocalServerSocket
import android.system.Os
import android.system.OsConstants
import android.system.StructPollfd
import java.io.IOException
import kotlin.concurrent.thread

/** Same process as ControlService. A rejected Activity finishes before showing a window. */
internal object CameraRequest {
    val session = CameraSession()

    fun reserve(kind: String, id: String?, lost: Runnable): Boolean {
        if (id == null || !id.matches(Regex("[a-f0-9]{32}"))) return false
        if (session.acquire(lost)) return true

        // am start -W completes before Windows creates the per-request forward.
        thread(name = "camera-reject") {
            try {
                LocalServerSocket("droidbridge.$kind.v1.$id").use { server ->
                    val poll = StructPollfd().apply {
                        fd = server.fileDescriptor
                        events = OsConstants.POLLIN.toShort()
                    }
                    if (Os.poll(arrayOf(poll), 5000) > 0) {
                        server.accept().use { client ->
                            val uid = client.peerCredentials.uid
                            if (uid == 2000 || uid == 0) {
                                client.soTimeout = 500
                                client.outputStream.write("ERROR session\n".toByteArray())
                            }
                        }
                    }
                }
            } catch (_: IOException) {
                // A duplicate request ID must not replace the active listener.
            } catch (_: android.system.ErrnoException) {
                // The short-lived rejection channel has gone away.
            }
        }
        return false
    }
}
