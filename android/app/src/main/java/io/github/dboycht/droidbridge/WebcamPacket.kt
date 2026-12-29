package io.github.dboycht.droidbridge

import java.io.OutputStream
import java.nio.ByteBuffer

/** One reusable webcam-v1 packet, owned exclusively by the encoder thread. */
internal class WebcamPacket {
    private var storage = ByteBuffer.allocate(HEADER + 65536)
    private var pending = 0

    fun prepare(payload: ByteBuffer, flags: Int, timeUs: Long) {
        check(pending == 0)
        val size = payload.remaining()
        require(size in 4..MAX_PAYLOAD)
        val start = payload.position()
        require(payload.get(start) == 0.toByte() && payload.get(start + 1) == 0.toByte() &&
            (payload.get(start + 2) == 1.toByte() ||
                (payload.get(start + 2) == 0.toByte() && payload.get(start + 3) == 1.toByte())))
        val total = HEADER + size
        if (storage.capacity() < total) {
            val capacity = maxOf(total, storage.capacity() * 2).coerceAtMost(HEADER + MAX_PAYLOAD)
            storage = ByteBuffer.allocate(capacity)
        }
        storage.clear()
        storage.putInt(size).putInt(flags).putLong(timeUs).put(payload)
        pending = total
    }

    fun writeTo(output: OutputStream) {
        check(pending != 0)
        output.write(storage.array(), 0, pending)
        pending = 0
    }

    private companion object {
        const val HEADER = 16
        const val MAX_PAYLOAD = 8 * 1024 * 1024
    }
}
