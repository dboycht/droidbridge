package io.github.dboycht.droidbridge

import android.Manifest
import android.content.ComponentName
import android.content.Intent
import android.content.ServiceConnection
import android.content.pm.PackageManager
import android.hardware.display.DisplayManager
import android.os.Bundle
import android.os.Handler
import android.os.IBinder
import android.os.Looper
import android.util.Size
import android.util.Range
import android.view.Gravity
import android.view.WindowManager
import android.widget.Button
import android.widget.LinearLayout
import android.widget.TextView
import android.widget.Toast
import androidx.activity.ComponentActivity
import androidx.activity.addCallback
import androidx.activity.result.contract.ActivityResultContracts
import androidx.camera.core.CameraSelector
import androidx.camera.core.Preview
import androidx.camera.core.resolutionselector.AspectRatioStrategy
import androidx.camera.core.resolutionselector.ResolutionSelector
import androidx.camera.core.resolutionselector.ResolutionStrategy
import androidx.camera.lifecycle.ProcessCameraProvider
import java.io.IOException

class WebcamActivity : ComponentActivity() {
    private lateinit var hint: TextView
    private lateinit var start: Button
    private var control: ControlService? = null
    private var stream: WebcamStream? = null
    private var provider: ProcessCameraProvider? = null
    private var preview: Preview? = null
    private var bound = false
    private var front = false
    private lateinit var profile: WebcamProfile
    private var stopped = false
    private var encoding = false
    @Volatile private var degrees = 0
    private var displayListener: DisplayManager.DisplayListener? = null
    private val handler = Handler(Looper.getMainLooper())
    private val timeout = Runnable { end("摄像头请求超时") }
    private val lost = Runnable { end("控制连接已断开") }
    private val permission = registerForActivityResult(ActivityResultContracts.RequestPermission()) {
        if (!stopped) {
            if (it) openCamera() else end("未获得相机权限", "permission")
        }
    }

    private val connection = object : ServiceConnection {
        override fun onServiceConnected(name: ComponentName, binder: IBinder) {
            if (stopped) return
            val service = (binder as ControlService.LocalBinder).service
            if (!service.acquireCamera(lost)) {
                end("请先连接电脑并结束其他拍摄任务")
                return
            }
            control = service
            try {
                stream = WebcamStream(intent.getStringExtra("request")!!, mainExecutor) { end(it) }
                stream?.accept {
                    if (!stopped) {
                        deadline(120000)
                        hint.text = "${profile.label} · 目标 ${profile.width}×${profile.height} · ${profile.fps} fps\n开启后通过 USB 发送画面，不传输声音。"
                        start.isEnabled = true
                    }
                }
            } catch (_: IOException) {
                end("无法建立摄像头通道")
            }
        }

        override fun onServiceDisconnected(name: ComponentName) = lost.run()
    }

    override fun onCreate(savedInstanceState: Bundle?) {
        super.onCreate(savedInstanceState)
        val lens = intent.getStringExtra("lens") ?: "back"
        if (lens !in setOf("front", "back") ||
            intent.getStringExtra("request")?.matches(Regex("[a-f0-9]{32}")) != true) {
            stopped = true
            finish()
            return
        }
        front = lens == "front"
        profile = WebcamProfile.parse(intent.getStringExtra("profile"))
        val gap = (24 * resources.displayMetrics.density).toInt()
        hint = TextView(this).apply {
            text = "正在连接 Windows…"
            textSize = 17f
            gravity = Gravity.CENTER
            setPadding(0, gap, 0, gap)
        }
        start = Button(this).apply {
            isEnabled = false
            text = if (front) "开启前置摄像头" else "开启后置摄像头"
            setOnClickListener {
                isEnabled = false
                if (checkSelfPermission(Manifest.permission.CAMERA) == PackageManager.PERMISSION_GRANTED)
                    openCamera()
                else permission.launch(Manifest.permission.CAMERA)
            }
        }
        setContentView(LinearLayout(this).apply {
            orientation = LinearLayout.VERTICAL
            gravity = Gravity.CENTER
            setPadding(gap, gap, gap, gap)
            addView(TextView(context).apply { text = "DroidBridge · USB 摄像头"; textSize = 22f })
            addView(hint)
            addView(start)
            addView(Button(context).apply {
                text = "停止并退出"
                setOnClickListener { end("摄像头已关闭") }
            })
        })
        onBackPressedDispatcher.addCallback(this) { end("摄像头已关闭") }
        deadline(8000)
        bound = bindService(Intent(this, ControlService::class.java), connection, BIND_AUTO_CREATE)
        if (!bound) lost.run()
    }

    private fun deadline(ms: Long) {
        handler.removeCallbacks(timeout)
        handler.postDelayed(timeout, ms)
    }

    private fun openCamera() {
        deadline(10000)
        hint.text = "正在启动摄像头…"
        window.addFlags(WindowManager.LayoutParams.FLAG_KEEP_SCREEN_ON)
        val future = ProcessCameraProvider.getInstance(this)
        future.addListener({
            if (stopped) return@addListener
            try {
                val cameras = future.get()
                provider = cameras
                val selector = if (front) CameraSelector.DEFAULT_FRONT_CAMERA else CameraSelector.DEFAULT_BACK_CAMERA
                val sizes = ResolutionSelector.Builder()
                    .setAspectRatioStrategy(AspectRatioStrategy.RATIO_16_9_FALLBACK_AUTO_STRATEGY)
                    .setResolutionStrategy(ResolutionStrategy(Size(profile.width, profile.height),
                        ResolutionStrategy.FALLBACK_RULE_CLOSEST_LOWER))
                    .build()
                val output = Preview.Builder().setResolutionSelector(sizes)
                    .setTargetFrameRate(Range(profile.fps, profile.fps)).build()
                preview = output
                output.setSurfaceProvider(mainExecutor) { request ->
                    if (stopped || encoding) {
                        request.willNotProvideSurface()
                        if (!stopped) end("相机配置已变化，请重新连接")
                        return@setSurfaceProvider
                    }
                    encoding = true
                    stream?.encode(request, profile, { degrees }) {
                        if (!stopped) {
                            handler.removeCallbacks(timeout)
                            start.visibility = Button.GONE
                            val size = request.resolution
                            val rate = profile.bitrate(size.width, size.height) / 1_000_000
                            hint.text = "正在发送 · ${profile.label} · $size\n目标 ${profile.fps} fps · $rate Mbps\n离开此页面将停止传输"
                        }
                    }
                }
                val camera = cameras.bindToLifecycle(this, selector, output)
                val info = camera.cameraInfo
                val display = window.decorView.display
                degrees = info.getSensorRotationDegrees(display.rotation)
                val listener = object : DisplayManager.DisplayListener {
                    override fun onDisplayAdded(id: Int) = Unit
                    override fun onDisplayRemoved(id: Int) = Unit
                    override fun onDisplayChanged(id: Int) {
                        if (!stopped && id == display.displayId)
                            degrees = info.getSensorRotationDegrees(display.rotation)
                    }
                }
                displayListener = listener
                getSystemService(DisplayManager::class.java).registerDisplayListener(listener, handler)
            } catch (_: Exception) {
                end("所选摄像头不可用", "camera")
            }
        }, mainExecutor)
    }

    private fun end(message: String, error: String? = null) {
        if (stopped) return
        stopped = true
        handler.removeCallbacks(timeout)
        displayListener?.let { getSystemService(DisplayManager::class.java).unregisterDisplayListener(it) }
        if (error != null) stream?.reject(error)
        stream?.close()
        preview?.let { provider?.unbind(it) }
        control?.releaseCamera(lost)
        if (bound) unbindService(connection)
        Toast.makeText(this, message, Toast.LENGTH_SHORT).show()
        finish()
    }

    override fun onStop() {
        end("摄像头已关闭")
        super.onStop()
    }
}
