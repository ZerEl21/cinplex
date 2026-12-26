package dev.cinplex.tv

import java.nio.ByteBuffer
import org.junit.Assert.assertArrayEquals
import org.junit.Assert.assertEquals
import org.junit.Assert.assertFalse
import org.junit.Assert.assertNull
import org.junit.Assert.assertTrue
import org.junit.Test

class Dv7ConverterTest {
    private val picture = nal(19, 40, 0, 0, 3, 1, 21, 22)
    private val el = nal(63, 2, 1, 8)
    private val hdr = nal(39, 9, 8, 7, 6)
    private val rpu = nal(62, 25, 16, 8, 32, -128)
    private val converted = nal(62, 25, 8, -128)
    private val converter = Dv7Converter {
        assertArrayEquals(rpu, it.bytes())
        ByteBuffer.wrap(converted)
    }

    private fun nal(type: Int, vararg payload: Byte) = byteArrayOf(0, 0, 0, 1, (type * 2).toByte(), 1, *payload)

    private fun ByteBuffer.bytes() = ByteArray(remaining()).also { duplicate().get(it) }

    @Test
    fun onlyElAndRpuChangeRegardlessOfOrderOrStartCodeLength() {
        val suffix = nal(40, 4)
        val short = picture.copyOfRange(1, picture.size)
        val frame = hdr + el + short + el + el + rpu + suffix + el
        for (buffer in listOf(ByteBuffer.allocateDirect(frame.size), ByteBuffer.allocate(frame.size))) {
            buffer.put(frame).flip()
            assertTrue(converter.convert(buffer))
            assertEquals(0, buffer.position())
            assertArrayEquals(hdr + short + converted + suffix, buffer.bytes())
        }
        val bl = ByteArray(256 * 1024) { 0x55 }
        val data = ByteBuffer.wrap(picture + bl + rpu + el + el)
        assertTrue(converter.convert(data))
        assertArrayEquals(picture + bl + converted, data.bytes())
    }

    @Test
    fun startCodesOnEitherSideOfTheScanWindow() {
        for (shift in -6..6) {
            val bl = picture + ByteArray(64 * 1024 + shift - picture.size) { 0x55 }
            val frame = ByteBuffer.wrap(bl + rpu + el)
            assertTrue(converter.convert(frame))
            assertArrayEquals(bl + converted, frame.bytes())
        }
    }

    @Test
    fun preserveOverlappingLargeSlicesAndParameterSets() {
        val large = picture + ByteArray(128 * 1024) { 5 }
        val frame = el + large + el + large + el + rpu
        val data = ByteBuffer.allocateDirect(frame.size)
        data.put(frame).flip()
        assertTrue(converter.convert(data))
        assertArrayEquals(large + large + converted, data.bytes())
        val config = nal(32, 7) + nal(33, 5) + nal(34, 3)
        val params = ByteBuffer.wrap(config)
        assertTrue(converter.convert(params))
        assertArrayEquals(config, params.bytes())
    }

    @Test
    fun declineAmbiguousOrCorruptSamplesWithoutChangingTheCodecBuffer() {
        val ok = picture + el + rpu
        val cases = listOf(
            picture, picture + el, picture + rpu, rpu + el, ok + rpu, ok + byteArrayOf(0, 0, 1),
            ok + byteArrayOf(0, 0, 0, 1, 1), ok.copyOf(ok.size - 1), byteArrayOf(1) + ok,
            picture + el + nal(62, 1, 2, -128), picture + el + nal(62, 25, 0, 0, 1, 4)
        )
        for (invalid in cases) {
            val data = ByteBuffer.wrap(invalid.copyOf())
            assertFalse(converter.convert(data))
            assertArrayEquals(invalid, data.bytes())
        }
        for (result in listOf(null, ByteBuffer.allocate(0), ByteBuffer.allocate(rpu.size + 1))) {
            val data = ByteBuffer.wrap(ok.copyOf())
            assertFalse(Dv7Converter { result }.convert(data))
            assertArrayEquals(ok, data.bytes())
        }
        assertFalse(converter.convert(ByteBuffer.wrap(ok).asReadOnlyBuffer()))
        for (layer in Dv7Layer.entries) assertNull(Dv7Converter.create(layer)) // JVM без нативной библиотеки Android.
    }
}
