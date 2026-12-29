package io.github.dboycht.droidbridge

import android.Manifest
import android.content.pm.PackageManager
import android.os.Bundle
import android.os.Handler
import android.os.Looper
import android.view.WindowManager
import android.widget.Button
import android.widget.LinearLayout
import android.widget.TextView
import android.widget.Toast
import androidx.activity.ComponentActivity
import androidx.activity.addCallback
import androidx.activity.result.contract.ActivityResultContracts
import androidx.camera.core.CameraSelector
import androidx.camera.core.ImageCapture
import androidx.camera.core.ImageCaptureException
import androidx.camera.core.Preview
import androidx.camera.lifecycle.ProcessCameraProvider
import androidx.camera.view.PreviewView
import java.io.ByteArrayOutputStream
import java.io.IOException

class PhotoActivity : ComponentActivity() {
    private val main = Handler(Looper.getMainLooper())
    private lateinit var preview: PreviewView
    private lateinit var hint: TextView
    private lateinit var shutter: Button
    private var channel: PhotoChannel? = null
    private var ending = false
    private var sending = false
    private var unbindCamera: (() -> Unit)? = null
    private val lost = Runnable { finishRequest("控制连接已断开") }
    private val deadline = Runnable { finishRequest("拍照请求超时") }

    private val permission = registerForActivityResult(ActivityResultContracts.RequestPermission()) {
        if (!ending) {
            if (it) openCamera() else cancel("ERROR permission", "未获得相机权限")
        }
    }

    override fun onCreate(savedInstanceState: Bundle?) {
        super.onCreate(savedInstanceState)
        if (!CameraRequest.reserve("photo", intent.getStringExtra("request"), lost)) {
            finish()
            return
        }
        window.addFlags(WindowManager.LayoutParams.FLAG_KEEP_SCREEN_ON)
        preview = PreviewView(this).apply { scaleType = PreviewView.ScaleType.FIT_CENTER }
        val ui = BridgeUi(this, dark = true)
        hint = ui.label(15f).apply {
            text = "正在连接 Windows…"
            accessibilityLiveRegion = android.view.View.ACCESSIBILITY_LIVE_REGION_POLITE
            setPadding(0, ui.dp(10), 0, ui.dp(10))
        }
        shutter = ui.action("拍照并复制到电脑", ActionStyle.PRIMARY).apply { isEnabled = false }
        val back = ui.action("取消", ActionStyle.SECONDARY).apply { setOnClickListener { cancel() } }
        ui.root.addView(preview, LinearLayout.LayoutParams(-1, 0, 1f))
        ui.root.addView(hint)
        ui.root.addView(LinearLayout(this).apply {
            addView(back, LinearLayout.LayoutParams(-2, -1))
            addView(shutter, LinearLayout.LayoutParams(0, -2, 1f).apply { marginStart = ui.dp(12) })
        })
        setContentView(ui.root)
        onBackPressedDispatcher.addCallback(this) { cancel() }
        timeout(8000)
        try {
            channel = PhotoChannel(intent.getStringExtra("request")!!) { message ->
                main.post { if (!ending) finishRequest(message) }
            }.also { it.start { main.post { requestCamera() } } }
        } catch (_: IOException) {
            finishRequest("无法建立照片通道")
        }
    }

    private fun timeout(ms: Long) {
        main.removeCallbacks(deadline)
        main.postDelayed(deadline, ms)
    }

    private fun requestCamera() {
        if (ending) return
        timeout(120000)
        if (checkSelfPermission(Manifest.permission.CAMERA) == PackageManager.PERMISSION_GRANTED) {
            openCamera()
        } else {
            hint.text = "请允许使用相机，以便拍照并发送到电脑"
            permission.launch(Manifest.permission.CAMERA)
        }
    }

    private fun openCamera() {
        hint.text = "正在打开相机…"
        val future = ProcessCameraProvider.getInstance(this)
        future.addListener({
            if (ending) return@addListener
            try {
                val provider = future.get()
                val finder = Preview.Builder().build()
                finder.setSurfaceProvider(preview.surfaceProvider)
                val capture = ImageCapture.Builder()
                    .setCaptureMode(ImageCapture.CAPTURE_MODE_MAXIMIZE_QUALITY).build()
                val lens = if (provider.hasCamera(CameraSelector.DEFAULT_BACK_CAMERA))
                    CameraSelector.DEFAULT_BACK_CAMERA else CameraSelector.DEFAULT_FRONT_CAMERA
                provider.bindToLifecycle(this, lens, finder, capture)
                unbindCamera = { provider.unbind(finder, capture) }
                hint.text = "仅发送本次拍摄的照片，不保存到相册"
                shutter.isEnabled = true
                shutter.setOnClickListener { takePhoto(capture) }
            } catch (_: Exception) {
                cancel("ERROR camera", "相机不可用")
            }
        }, mainExecutor)
    }

    private fun takePhoto(capture: ImageCapture) {
        if (ending || !shutter.isEnabled) return
        shutter.isEnabled = false
        shutter.text = "处理中…"
        hint.text = "正在拍照…"
        capture.targetRotation = preview.display.rotation
        val jpeg = ByteArrayOutputStream()
        val output = ImageCapture.OutputFileOptions.Builder(jpeg).build()
        capture.takePicture(output, mainExecutor, object : ImageCapture.OnImageSavedCallback {
            override fun onError(exception: ImageCaptureException) {
                if (!ending) cancel("ERROR camera", "拍照失败")
            }

            override fun onImageSaved(result: ImageCapture.OutputFileResults) {
                if (ending) return
                if (jpeg.size() !in 1..67108864) {
                    cancel("ERROR size", "照片大小超出范围")
                    return
                }
                sending = true
                hint.text = "正在发送原图…"
                timeout(30000)
                channel?.send(jpeg) {
                    main.post {
                        if (!ending) {
                            hint.text = "等待 Windows 写入剪贴板…"
                            timeout(10000)
                        }
                    }
                }
            }
        })
    }

    private fun cancel(reason: String = "CANCEL", message: String = "已取消拍照") {
        if (ending) return
        val current = channel
        if (sending || current == null) {
            finishRequest(if (sending) "传输已中止，请检查电脑剪贴板" else message)
            return
        }
        ending = true
        shutter.isEnabled = false
        main.removeCallbacks(deadline)
        main.postDelayed({ finishRequest(message) }, 1000)
        current.cancel(reason) { main.post { finishRequest(message) } }
    }

    private fun finishRequest(message: String) {
        if (isFinishing || isDestroyed) return
        ending = true
        main.removeCallbacks(deadline)
        releaseRequest()
        Toast.makeText(this, message, Toast.LENGTH_SHORT).show()
        finish()
    }

    private fun releaseRequest() {
        channel?.close()
        unbindCamera?.invoke()
        unbindCamera = null
        CameraRequest.session.release(lost)
    }

    override fun onDestroy() {
        ending = true
        main.removeCallbacksAndMessages(null)
        releaseRequest()
        super.onDestroy()
    }
}
