package io.github.dboycht.droidbridge

import android.app.Activity
import android.content.ComponentName
import android.content.Intent
import android.content.ServiceConnection
import android.os.IBinder
import android.os.Build
import android.app.NotificationManager
import android.os.Bundle
import android.provider.Settings
import android.widget.Button
import android.widget.TextView

class MainActivity : Activity() {
    private lateinit var status: TextView
    private lateinit var hint: TextView
    private var service: ControlService? = null
    private var bound = false
    private lateinit var notifyButton: Button
    private lateinit var exitButton: Button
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
        val ui = BridgeUi(this)
        ui.header("USB  ·  " + BuildConfig.VERSION_NAME)
        status = ui.label(28f, true).apply { text = "正在检查连接…" }
        hint = ui.label(17f)
        ui.body(status, hint)
        notifyButton = ui.action("开启连接通知", ActionStyle.SECONDARY).apply {
            setOnClickListener {
                val prefs = getPreferences(MODE_PRIVATE)
                if (Build.VERSION.SDK_INT >= 33 && !prefs.getBoolean("requested", false)) {
                    prefs.edit().putBoolean("requested", true).apply()
                    requestPermissions(arrayOf(android.Manifest.permission.POST_NOTIFICATIONS), 1)
                } else {
                    startActivity(Intent(Settings.ACTION_APP_NOTIFICATION_SETTINGS)
                        .putExtra(Settings.EXTRA_APP_PACKAGE, packageName))
                }
            }
        }
        exitButton = ui.action("退出", ActionStyle.STOP).apply {
            setOnClickListener {
                service?.disconnect()
                finish()
            }
        }
        ui.bottom(notifyButton)
        ui.bottom(exitButton)
        setContentView(ui.root)
    }

    override fun onStart() {
        super.onStart()
        bound = bindService(Intent(this, ControlService::class.java), connection, BIND_AUTO_CREATE)
        if (!bound) render(ControlServer.State.FAILED)
    }

    override fun onResume() {
        super.onResume()
        notifyButton.visibility = if (!getSystemService(NotificationManager::class.java).areNotificationsEnabled()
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
                "用 USB 数据线连接电脑，在手机上允许 USB 调试。\n\n在电脑端选中此手机，点击「发起握手」。"
            ControlServer.State.CONNECTED -> "已连接 Windows" to
                "可在电脑端使用投屏、拍照或摄像头。\n切换到其他应用时，USB 连接会保持。"
            ControlServer.State.FAILED -> "无法开启控制通道" to
                "请退出后重新打开 DroidBridge。"
        }
        exitButton.text = if (state == ControlServer.State.CONNECTED) "结束并退出" else "退出"
        status.text = title
        hint.text = detail
    }
}
