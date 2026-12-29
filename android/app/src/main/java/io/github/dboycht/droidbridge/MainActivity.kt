package io.github.dboycht.droidbridge

import android.app.Activity
import android.os.Bundle
import android.view.Gravity
import android.widget.Button
import android.widget.LinearLayout
import android.widget.TextView
import java.io.IOException

class MainActivity : Activity() {
    private lateinit var status: TextView
    private lateinit var hint: TextView
    private var server: ControlServer? = null
    private var generation = 0

    override fun onCreate(savedInstanceState: Bundle?) {
        super.onCreate(savedInstanceState)
        fun label(size: Float) = TextView(this).apply {
            textSize = size
            gravity = Gravity.CENTER
        }
        val gap = (24 * resources.displayMetrics.density).toInt()
        status = label(26f)
        hint = label(16f)
        setContentView(LinearLayout(this).apply {
            orientation = LinearLayout.VERTICAL
            gravity = Gravity.CENTER
            setPadding(gap, gap, gap, gap)
            addView(label(16f).apply { text = "DroidBridge  ·  " + BuildConfig.VERSION_NAME })
            addView(status.apply { setPadding(0, gap, 0, gap / 2) })
            addView(hint.apply { setPadding(0, 0, 0, gap) })
            addView(Button(context).apply {
                text = "结束并退出"
                setOnClickListener { finish() }
            })
        })
    }

    override fun onStart() {
        super.onStart()
        val current = ++generation
        try {
            server = ControlServer { state ->
                runOnUiThread { if (current == generation) render(state) }
            }.also { it.start() }
        } catch (_: IOException) {
            render(ControlServer.State.FAILED)
        }
    }

    override fun onStop() {
        generation++
        server?.close()
        server = null
        super.onStop()
    }

    private fun render(state: ControlServer.State) {
        val (title, detail) = when (state) {
            ControlServer.State.WAITING -> "等待电脑连接" to
                "请用 USB 数据线连接电脑，允许 USB 调试后，在 Windows 端发起握手。"
            ControlServer.State.CONNECTED -> "已连接 Windows" to
                "控制通道已建立。请保持此页面可见，离开页面会断开连接。"
            ControlServer.State.FAILED -> "无法开启控制通道" to
                "请退出后重新打开 DroidBridge。"
        }
        status.text = title
        hint.text = detail
    }
}
