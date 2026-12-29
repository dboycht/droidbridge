package io.github.dboycht.droidbridge

import android.net.LocalSocket
import android.os.SystemClock
import android.util.JsonReader
import android.util.JsonToken
import android.util.MalformedJsonException
import java.io.EOFException
import java.io.IOException
import java.io.StringReader
import java.nio.ByteBuffer
import java.nio.charset.CharacterCodingException

internal class ControlSession(private val socket: LocalSocket) {
    private val input = socket.inputStream.buffered()
    private val line = ByteArray(4096)

    private fun send(message: String) {
        socket.outputStream.write((message + "\n").toByteArray())
    }

    fun run(connected: () -> Unit) {
        try {
            val hello = readMessage(3000)
            require(hello["type"] == "hello" && hello["app"] is String &&
                (hello["app"] as String).isNotBlank() && hello["v"] is Long)
            if (hello["v"] != 1L) {
                send("""{"type":"error","code":"unsupported_version"}""")
                return
            }
            send("""{"type":"welcome","v":1,"app":"${BuildConfig.VERSION_NAME}"}""")
            connected()
            var next = 1L
            while (true) {
                val ping = readMessage(15000)
                require(ping["type"] == "ping" && ping["id"] == next)
                send("""{"type":"pong","id":$next}""")
                next++
            }
        } catch (_: IllegalArgumentException) {
            send("""{"type":"error","code":"bad_message"}""")
        }
    }

    // Bound the whole frame, including peers trickling one byte at a time.
    private fun readMessage(timeoutMs: Long): Map<String, Any> {
        val deadline = SystemClock.elapsedRealtime() + timeoutMs
        var size = 0
        while (true) {
            val left = deadline - SystemClock.elapsedRealtime()
            if (left <= 0) throw IOException("Frame timeout")
            if (input.available() == 0) socket.soTimeout = left.toInt()
            val byte = input.read()
            if (byte == -1) throw EOFException()
            if (byte == 10) break
            require(size < line.size)
            line[size++] = byte.toByte()
        }
        try {
            val text = Charsets.UTF_8.newDecoder().decode(ByteBuffer.wrap(line, 0, size))
            val fields = mutableMapOf<String, Any>()
            JsonReader(StringReader(text.toString())).use { reader ->
                reader.beginObject()
                while (reader.hasNext()) {
                    val name = reader.nextName()
                    if (name !in setOf("type", "app", "v", "id")) {
                        reader.skipValue()
                        continue
                    }
                    require(name !in fields)
                    fields[name] = when (reader.peek()) {
                        JsonToken.STRING -> reader.nextString()
                        JsonToken.NUMBER -> reader.nextString().toLong()
                        else -> throw IllegalArgumentException()
                    }
                }
                reader.endObject()
                require(reader.peek() == JsonToken.END_DOCUMENT)
            }
            return fields
        } catch (e: Exception) {
            when (e) {
                is CharacterCodingException, is MalformedJsonException,
                is EOFException, is IllegalStateException -> throw IllegalArgumentException(e)
                else -> throw e
            }
        }
    }
}
