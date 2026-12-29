package io.github.dboycht.droidbridge

import android.app.Activity
import android.app.AlertDialog
import android.graphics.drawable.GradientDrawable
import android.text.Html
import android.text.method.LinkMovementMethod
import android.widget.LinearLayout
import android.widget.ScrollView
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
        ui.header("关于") { showAbout(ui) }
        status = ui.label(28f, true).apply { text = "正在检查连接…" }
        hint = ui.label(17f)
        ui.body(status, hint, R.drawable.ic_link)
        notifyButton = ui.action("开启连接通知", ActionStyle.PRIMARY).apply {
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

    private fun showAbout(ui: BridgeUi) {
        val dialog = AlertDialog.Builder(this).create()
        val content = LinearLayout(this).apply {
            orientation = LinearLayout.VERTICAL
            val padding = ui.dp(24)
            setPadding(padding, padding, padding, padding)
            background = GradientDrawable().apply {
                cornerRadius = padding.toFloat()
                setColor(0xfffaf9f5.toInt())
            }
            addView(TextView(context).apply {
                textSize = 17f
                gravity = android.view.Gravity.CENTER
                setTextColor(0xff211e1b.toInt())
                setLinkTextColor(0xff795438.toInt())
                movementMethod = LinkMovementMethod.getInstance()
                text = Html.fromHtml(
                    "<big><b>DroidBridge</b></big><br>版本 ${BuildConfig.VERSION_NAME}<br><br>" +
                        "作者　Mizuki<br>许可　CC BY-NC 4.0<br><br>" +
                        "<a href=\"https://github.com/dboycht/droidbridge\">github.com/dboycht/droidbridge</a>",
                    Html.FROM_HTML_MODE_COMPACT
                )
                setPadding(0, 0, 0, padding)
            })
            addView(ui.action("关闭", ActionStyle.PRIMARY).apply {
                setOnClickListener { dialog.dismiss() }
            })
        }
        dialog.setView(ScrollView(this).apply { addView(content) })
        dialog.window?.setBackgroundDrawableResource(android.R.color.transparent)
        dialog.show()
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
                "连接数据线，允许 USB 调试。\n在电脑端选中手机并发起连接。"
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
