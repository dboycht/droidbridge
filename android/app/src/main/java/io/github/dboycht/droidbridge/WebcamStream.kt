package io.github.dboycht.droidbridge

import android.media.MediaCodec
import android.media.MediaCodecInfo
import android.media.MediaFormat
import android.net.LocalServerSocket
import android.net.LocalSocket
import android.system.Os
import android.system.OsConstants
import android.view.Surface
import androidx.camera.core.SurfaceRequest
import java.io.Closeable
import java.io.DataOutputStream
import java.io.IOException
import java.nio.ByteBuffer
import java.util.concurrent.Executor
import kotlin.concurrent.thread

internal class WebcamStream(
    id: String,
    private val main: Executor,
    private val ended: (String) -> Unit
) : Closeable {
    private val listener = LocalServerSocket("droidbridge.webcam.v1.$id")
    @Volatile private var peer: LocalSocket? = null
    @Volatile private var closed = false
    @Volatile private var streaming = false

    fun accept(ready: () -> Unit) {
        thread(name = "webcam-peer") {
            try {
                while (!closed) {
                    val socket = listener.accept()
                    socket.use {
                        val uid = it.peerCredentials.uid
                        if (uid != 0 && uid != 2000) return@use
                        peer = it
                        if (closed) return@thread
                        it.outputStream.write("READY\n".toByteArray())
                        main.execute(ready)
                        // There is no incoming payload. EOF also cancels the permission wait.
                        it.inputStream.read()
                        breakConnection()
                        return@thread
                    }
                }
            } catch (_: IOException) {
                breakConnection()
            }
        }
    }

    private fun breakConnection() {
        if (!closed) main.execute { ended("电脑已断开摄像头") }
    }

    fun reject(reason: String) {
        if (!streaming) runCatching {
            peer?.outputStream?.write("ERROR $reason\n".toByteArray())
        }
    }

    fun encode(request: SurfaceRequest, rotation: () -> Int, onFirstFrame: () -> Unit) {
        thread(name = "webcam-avc") {
            var codec: MediaCodec? = null
            var surface: Surface? = null
            var supplied = false
            try {
                val socket = peer ?: throw IOException()
                val size = request.resolution
                val format = MediaFormat.createVideoFormat("video/avc", size.width, size.height).apply {
                    setInteger(MediaFormat.KEY_COLOR_FORMAT,
                        MediaCodecInfo.CodecCapabilities.COLOR_FormatSurface)
                    setInteger(MediaFormat.KEY_BIT_RATE, if (size.width >= 1920) 8000000 else 4000000)
                    setInteger(MediaFormat.KEY_FRAME_RATE, 30)
                    setInteger(MediaFormat.KEY_I_FRAME_INTERVAL, 1)
                    setInteger(MediaFormat.KEY_MAX_B_FRAMES, 0)
                }
                val encoder = MediaCodec.createEncoderByType("video/avc")
                codec = encoder
                encoder.configure(format, null, null, MediaCodec.CONFIGURE_FLAG_ENCODE)
                surface = encoder.createInputSurface()
                encoder.start()
                if (closed) return@thread
                request.provideSurface(surface, main) {
                    it.surface.release()
                    if (!closed) ended("相机已停止")
                }
                supplied = true
                val out = DataOutputStream(socket.outputStream.buffered(65536))
                streaming = true
                out.writeBytes("H264 ${size.width} ${size.height} 30\n")
                out.flush()
                drain(encoder, out, rotation, onFirstFrame)
            } catch (_: Exception) {
                if (!closed) main.execute { ended("摄像头编码或传输失败") }
            } finally {
                if (!supplied) {
                    request.willNotProvideSurface()
                    surface?.release()
                }
                runCatching { codec?.release() }
            }
        }
    }

    private fun drain(codec: MediaCodec, out: DataOutputStream, rotation: () -> Int,
                      onFirstFrame: () -> Unit) {
        val info = MediaCodec.BufferInfo()
        var base: Long? = null
        var configured = false
        var buffer = ByteArray(65536)
        while (!closed) {
            val index = codec.dequeueOutputBuffer(info, 100000)
            if (index == MediaCodec.INFO_OUTPUT_FORMAT_CHANGED) {
                val format = codec.outputFormat
                val sps = format.getByteBuffer("csd-0")!!.bytes()
                val pps = format.getByteBuffer("csd-1")?.bytes() ?: byteArrayOf()
                val config = sps + pps
                packet(out, config, config.size, 2, 0)
                configured = true
            }
            if (index < 0) continue
            try {
                if (info.flags and MediaCodec.BUFFER_FLAG_END_OF_STREAM != 0) throw IOException()
                if (info.size == 0 || info.flags and MediaCodec.BUFFER_FLAG_CODEC_CONFIG != 0) continue
                val key = info.flags and MediaCodec.BUFFER_FLAG_KEY_FRAME != 0
                if (!configured || (base == null && !key)) continue
                require(info.size in 1..8388608)
                if (buffer.size < info.size) buffer = ByteArray(info.size)
                codec.getOutputBuffer(index)!!.get(buffer, 0, info.size)
                val first = base == null
                val start = base ?: info.presentationTimeUs.also { base = it }
                val flags = ((rotation() / 90) shl 8) or (if (key) 1 else 0)
                packet(out, buffer, info.size, flags, info.presentationTimeUs - start)
                if (first) main.execute(onFirstFrame)
            } finally {
                codec.releaseOutputBuffer(index, false)
            }
        }
    }

    private fun ByteBuffer.bytes() = ByteArray(remaining()).also { get(it) }

    private fun packet(out: DataOutputStream, data: ByteArray, length: Int, flags: Int, time: Long) {
        require(length in 4..8388608 && data[0] == 0.toByte() && data[1] == 0.toByte() &&
            (data[2] == 1.toByte() || (data[2] == 0.toByte() && data[3] == 1.toByte())))
        out.writeInt(length)
        out.writeInt(flags)
        out.writeLong(time)
        out.write(data, 0, length)
        out.flush()
    }

    override fun close() {
        if (closed) return
        closed = true
        runCatching { Os.shutdown(listener.fileDescriptor, OsConstants.SHUT_RDWR) }
        runCatching { listener.close() }
        peer?.let {
            runCatching { it.shutdownInput() }
            runCatching { it.shutdownOutput() }
            runCatching { it.close() }
        }
    }
}
