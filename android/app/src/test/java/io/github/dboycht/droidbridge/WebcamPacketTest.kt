package io.github.dboycht.droidbridge

import java.io.ByteArrayOutputStream
import java.nio.ByteBuffer
import org.junit.Assert.*
import org.junit.Test

class WebcamPacketTest {
    @Test fun respectsCodecRangeAndOwnsBytesBeforeRelease() {
        val input = ByteBuffer.allocateDirect(7)
        input.put(byteArrayOf(42, 0, 0, 0, 1, 101, 42))
        input.position(1).limit(6)
        val packet = WebcamPacket()
        packet.prepare(input, 0x301, 0x0102030405060708L)
        input.put(5, 0)
        val output = ByteArrayOutputStream()
        packet.writeTo(output)
        assertArrayEquals(byteArrayOf(
            0,0,0,5, 0,0,3,1, 1,2,3,4,5,6,7,8, 0,0,0,1,101
        ), output.toByteArray())
    }

    @Test fun writesOncePerFrameWithoutStaleTailAfterGrowth() {
        val sizes = mutableListOf<Int>()
        val output = object : ByteArrayOutputStream() {
            override fun write(b: ByteArray, off: Int, len: Int) {
                sizes.add(len)
                super.write(b, off, len)
            }
        }
        val packet = WebcamPacket()
        val large = ByteArray(100000).apply { this[2] = 1; this[3] = 101 }
        packet.prepare(ByteBuffer.wrap(large), 1, 0)
        packet.writeTo(output)
        packet.prepare(ByteBuffer.wrap(byteArrayOf(0,0,1,65)), 0, 33333)
        packet.writeTo(output)
        assertEquals(listOf(100016, 20), sizes)
        assertEquals(100036, output.size())
    }

    @Test fun rejectsInvalidAnnexBAndOversizedFrames() {
        val packet = WebcamPacket()
        for (bytes in listOf(byteArrayOf(0,0,1), byteArrayOf(1,2,3,4),
            ByteArray(8388609).apply { this[2] = 1 })) {
            assertThrows(IllegalArgumentException::class.java) {
                packet.prepare(ByteBuffer.wrap(bytes), 0, 0)
            }
        }
    }

    @Test fun cannotOverwriteUnsentConfigOrReplayIt() {
        val packet = WebcamPacket()
        val config = byteArrayOf(0,0,1,103,0,0,1,104)
        packet.prepare(ByteBuffer.wrap(config), 2, 0)
        assertThrows(IllegalStateException::class.java) {
            packet.prepare(ByteBuffer.wrap(config), 2, 0)
        }
        val output = ByteArrayOutputStream()
        packet.writeTo(output)
        assertEquals(2, ByteBuffer.wrap(output.toByteArray()).getInt(4))
        assertThrows(IllegalStateException::class.java) { packet.writeTo(output) }
    }
}
