package io.github.dboycht.droidbridge

import android.app.Activity
import android.content.ComponentName
import android.content.Intent
import android.content.ServiceConnection
import android.os.IBinder
import android.os.Build
import android.app.NotificationManager
import android.os.Bundle
import android.view.Gravity
import android.widget.Button
import android.widget.LinearLayout
import android.widget.TextView

class MainActivity : Activity() {
    private lateinit var status: TextView
    private lateinit var hint: TextView
    private var service: ControlService? = null
    private var bound = false
    private lateinit var notifyButton: Button
    private val connection = object : ServiceConnection {
        override fun onServiceConnected(name: ComponentName, binder: IBinder) {
            service = (binder as ControlService.LocalBinder).service
            service?.attach(::render)
        }

        override fun onServiceDisconnected(name: ComponentName) {
            service = null
            render(ControlServer.State.FAILED)
        }
    }

    override fun onCreate(savedInstanceState: Bundle?) {
        super.onCreate(savedInstanceState)
        fun label(size: Float) = TextView(this).apply {
            textSize = size
            gravity = Gravity.CENTER
        }
        val gap = (24 * resources.displayMetrics.density).toInt()
        status = label(26f)
        hint = label(16f)
        notifyButton = Button(this).apply {
            text = "允许在通知栏断开连接"
            setOnClickListener {
                if (Build.VERSION.SDK_INT >= 33) {
                    requestPermissions(arrayOf(android.Manifest.permission.POST_NOTIFICATIONS), 1)
                }
            }
        }
        setContentView(LinearLayout(this).apply {
            orientation = LinearLayout.VERTICAL
            gravity = Gravity.CENTER
            setPadding(gap, gap, gap, gap)
            addView(label(16f).apply { text = "DroidBridge  ·  " + BuildConfig.VERSION_NAME })
            addView(status.apply { setPadding(0, gap, 0, gap / 2) })
            addView(hint.apply { setPadding(0, 0, 0, gap) })
            addView(notifyButton)
            addView(Button(context).apply {
                text = "结束并退出"
                setOnClickListener {
                    service?.disconnect()
                    finish()
                }
            })
        })
    }

    override fun onStart() {
        super.onStart()
        bound = bindService(Intent(this, ControlService::class.java), connection, BIND_AUTO_CREATE)
        if (!bound) render(ControlServer.State.FAILED)
    }

    override fun onResume() {
        super.onResume()
        notifyButton.visibility = if (Build.VERSION.SDK_INT >= 33 &&
            !getSystemService(NotificationManager::class.java).areNotificationsEnabled()
        ) Button.VISIBLE else Button.GONE
    }

    override fun onStop() {
        service?.detach()
        service = null
        if (bound) unbindService(connection)
        bound = false
        super.onStop()
    }

    private fun render(state: ControlServer.State) {
        val (title, detail) = when (state) {
            ControlServer.State.WAITING -> "等待电脑连接" to
                "请用 USB 数据线连接电脑，允许 USB 调试后，在 Windows 端发起握手。"
            ControlServer.State.CONNECTED -> "已连接 Windows" to
                "现在可以切换到其他应用。需要断开时，请返回此页或使用连接通知。"
            ControlServer.State.FAILED -> "无法开启控制通道" to
                "请退出后重新打开 DroidBridge。"
        }
        status.text = title
        hint.text = detail
    }
}
