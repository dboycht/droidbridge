package io.github.dboycht.droidbridge

import java.io.ByteArrayInputStream
import java.io.EOFException
import java.io.IOException
import org.junit.Assert.*
import org.junit.Test

class ControlFramesTest {
    @Test fun coalescedHeartbeatsShareOneSocketRead() {
        val input = object : ByteArrayInputStream("first\r\nsecond\n".toByteArray()) {
            override fun available(): Int = error("No per-byte socket probes")
        }
        val timeouts = mutableListOf<Int>()
        val frames = ControlFrames(input, { 0L }) { timeouts.add(it) }
        assertEquals("first\r", Charsets.UTF_8.decode(frames.read(3000)).toString())
        assertEquals("second", Charsets.UTF_8.decode(frames.read(15000)).toString())
        assertEquals(listOf(3000), timeouts)
    }

    @Test fun delimiterMayArriveAfterFullBlock() {
        val data = "a".repeat(4096) + "\nb\n"
        val frames = ControlFrames(data.byteInputStream(), { 0L }) {}
        assertEquals(4096, frames.read(3000).remaining())
        assertEquals('b'.code, frames.read(3000).get().toInt())
    }

    @Test fun oversizedAndTruncatedFramesAreRejected() {
        val oversized = ControlFrames(("a".repeat(4097) + "\n").byteInputStream(), { 0L }) {}
        assertThrows(IllegalArgumentException::class.java) { oversized.read(3000) }
        val partial = ControlFrames("ab".byteInputStream(), { 0L }) {}
        assertThrows(EOFException::class.java) { partial.read(3000) }
    }

    @Test fun slowFragmentsDoNotResetDeadline() {
        var now = 0L
        val timeouts = mutableListOf<Int>()
        val stream = object : ByteArrayInputStream("ab\n".toByteArray()) {
            override fun read(b: ByteArray, off: Int, len: Int): Int {
                now += 1000
                return super.read(b, off, 1)
            }
        }
        val frames = ControlFrames(stream, { now }) { timeouts.add(it) }
        assertThrows(IOException::class.java) { frames.read(3000) }
        assertEquals(listOf(3000, 2000, 1000), timeouts)
    }
}
