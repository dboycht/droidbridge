package io.github.dboycht.droidbridge

import java.io.EOFException
import java.io.IOException
import java.io.InputStream
import java.nio.ByteBuffer

/** One reader per socket. Returned bytes are valid until the next read. */
internal class ControlFrames(
    private val input: InputStream,
    private val now: () -> Long,
    private val setTimeout: (Int) -> Unit
) {
    private val block = ByteArray(4096)
    private val frame = ByteArray(4096)
    private var cursor = 0
    private var end = 0

    fun read(timeoutMs: Long): ByteBuffer {
        val deadline = now() + timeoutMs
        var size = 0
        while (true) {
            if (cursor == end) {
                val remaining = deadline - now()
                if (remaining <= 0) throw IOException("Frame timeout")
                setTimeout(remaining.toInt())
                val count = input.read(block)
                if (count < 0) throw EOFException()
                if (now() >= deadline) throw IOException("Frame timeout")
                cursor = 0
                end = count
            }
            val start = cursor
            while (cursor < end && block[cursor] != 10.toByte()) cursor++
            val length = cursor - start
            require(size + length <= frame.size)
            block.copyInto(frame, size, start, cursor)
            size += length
            if (cursor < end) {
                cursor++
                return ByteBuffer.wrap(frame, 0, size)
            }
        }
    }
}
