package io.github.dboycht.droidbridge

/** Main-thread only. Reserve before either Activity can request permission or open a lens. */
internal class CameraSession {
    private var online = false
    private var owner: Runnable? = null

    fun connect() { online = true }

    fun acquire(onDisconnect: Runnable): Boolean {
        if (!online || owner != null) return false
        owner = onDisconnect
        return true
    }

    fun release(onDisconnect: Runnable) {
        if (owner === onDisconnect) owner = null
    }

    fun disconnect() {
        online = false
        val previous = owner
        owner = null
        previous?.run()
    }
}
