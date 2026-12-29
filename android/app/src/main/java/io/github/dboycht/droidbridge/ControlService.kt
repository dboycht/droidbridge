package io.github.dboycht.droidbridge

import android.app.Notification
import android.app.NotificationChannel
import android.app.NotificationManager
import android.app.PendingIntent
import android.app.Service
import android.content.Intent
import android.os.Binder
import android.os.Handler
import android.os.Looper
import java.io.IOException

/** Bound while waiting. Only an established USB session keeps the service started. */
class ControlService : Service() {
    internal inner class LocalBinder : Binder() {
        val service get() = this@ControlService
    }

    private val main = Handler(Looper.getMainLooper())
    private var server: ControlServer? = null
    private var state = ControlServer.State.WAITING
    private var generation = 0
    private var observer: ((ControlServer.State) -> Unit)? = null
    private var cameraOwner: Runnable? = null

    internal fun acquireCamera(owner: Runnable): Boolean {
        if (state != ControlServer.State.CONNECTED || cameraOwner != null) return false
        cameraOwner = owner
        return true
    }

    internal fun releaseCamera(owner: Runnable) {
        if (cameraOwner === owner) cameraOwner = null
    }

    override fun onBind(intent: Intent): Binder = LocalBinder()

    internal fun attach(render: (ControlServer.State) -> Unit) {
        observer = render
        if (server == null) listen()
        render(state)
    }

    internal fun detach() {
        observer = null
        if (state != ControlServer.State.CONNECTED) closeServer()
    }

    private fun listen() {
        val current = ++generation
        try {
            state = ControlServer.State.WAITING
            server = ControlServer { next ->
                main.post {
                    if (current == generation) transition(next)
                }
            }.also { it.start() }
        } catch (_: IOException) {
            state = ControlServer.State.FAILED
        }
    }

    private fun transition(next: ControlServer.State) {
        if (next == state) return
        state = next
        if (next == ControlServer.State.CONNECTED) {
            try {
                // The activity is visible when the handshake completes.
                startService(Intent(this, ControlService::class.java))
                startForeground(1, notification())
            } catch (_: RuntimeException) {
                closeServer()
                state = ControlServer.State.FAILED
                stopSession()
            }
        } else {
            if (observer == null || next == ControlServer.State.FAILED) closeServer()
            stopSession()
        }
        observer?.invoke(state)
    }

    private fun notification(): Notification {
        val channel = "usb_session"
        getSystemService(NotificationManager::class.java).createNotificationChannel(
            NotificationChannel(channel, "USB 连接", NotificationManager.IMPORTANCE_LOW)
        )
        val open = PendingIntent.getActivity(this, 0,
            Intent(this, MainActivity::class.java), PendingIntent.FLAG_IMMUTABLE)
        val end = PendingIntent.getService(this, 1,
            Intent(this, ControlService::class.java).setAction(DISCONNECT),
            PendingIntent.FLAG_IMMUTABLE)
        return Notification.Builder(this, channel)
            .setSmallIcon(R.drawable.ic_link)
            .setContentTitle("DroidBridge · 已连接 Windows")
            .setContentText("USB 控制通道运行中，点按返回连接页面")
            .setContentIntent(open)
            .addAction(Notification.Action.Builder(null, "断开连接", end).build())
            .setOngoing(true)
            .build()
    }

    override fun onStartCommand(intent: Intent?, flags: Int, startId: Int): Int {
        if (intent?.action == DISCONNECT) disconnect()
        return START_NOT_STICKY
    }

    internal fun disconnect() {
        closeServer()
        stopSession()
        state = ControlServer.State.WAITING
        if (observer != null) listen()
        observer?.invoke(state)
    }

    private fun stopSession() {
        cameraOwner?.run()
        cameraOwner = null
        stopForeground(STOP_FOREGROUND_REMOVE)
        stopSelf()
    }

    private fun closeServer() {
        generation++
        server?.close()
        server = null
    }

    override fun onDestroy() {
        closeServer()
        super.onDestroy()
    }

    private companion object {
        const val DISCONNECT = "io.github.dboycht.droidbridge.DISCONNECT"
    }
}
