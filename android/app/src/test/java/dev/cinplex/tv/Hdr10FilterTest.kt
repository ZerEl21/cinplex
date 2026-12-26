package dev.cinplex.tv

import java.nio.ByteBuffer
import org.junit.Assert.assertArrayEquals
import org.junit.Assert.assertEquals
import org.junit.Assert.assertFalse
import org.junit.Assert.assertTrue
import org.junit.Test

class Hdr10FilterTest {
    private val filter = Hdr10Filter()
    private val picture = nal(19, byteArrayOf(1, 0, 0, 3, 1, 5))
    private val t35 = byteArrayOf(-75, 0, 60, 0, 1, 4, 1)
    private val plus = byteArrayOf(4, 7) + t35
    private val light = byteArrayOf(-112, 4, 3, -24, 0, 20)
    private val captions = byteArrayOf(4, 7, -75, 0, 49, 71, 65, 57, 52)

    private fun nal(type: Int, bytes: ByteArray) = byteArrayOf(0, 0, 0, 1, (type * 2).toByte(), 1) + bytes

    private fun sei(bytes: ByteArray, type: Int = 39) = nal(type, bytes + 0x80.toByte())

    private fun checkFrame(frame: ByteArray, expected: ByteArray) {
        for (buffer in listOf(ByteBuffer.allocateDirect(frame.size), ByteBuffer.allocate(frame.size))) {
            buffer.put(frame).flip()
            assertTrue(filter.strip(buffer))
            assertEquals(0, buffer.position())
            assertArrayEquals(expected, ByteArray(buffer.remaining()).also { buffer.get(it) })
        }
    }

    @Test
    fun removeOnlyRegisteredHdr10PlusIncludingMixedPrefixAndSuffixSei() {
        val short = sei(plus).drop(1).toByteArray()
        val rpu = nal(62, byteArrayOf(25, 16, -128))
        val frame = short + sei(light + plus + captions + plus) + picture + rpu + sei(plus + light, 40)
        checkFrame(frame, sei(light + captions) + picture + rpu + sei(light, 40))
        checkFrame(sei(plus) + picture + sei(plus, 40), picture)
    }

    @Test
    fun preserveEscapingExtendedSizesAndMessageBoundaries() {
        val extended = byteArrayOf(-1, 2, -1, 5) + ByteArray(260) { 12 }
        val escaped = byteArrayOf(5, 6, 0, 0, 3, 0, 0, 3, 1, 6)
        val dynamic = byteArrayOf(4, -1, 7) + t35 + ByteArray(252) { 6 } + byteArrayOf(0, 0, 3, 2)
        checkFrame(sei(extended + dynamic + escaped) + picture, sei(extended + escaped) + picture)
        val large = picture + ByteArray(192 * 1024) { 42 }
        checkFrame(sei(plus) + large + sei(plus) + large, large + large)
    }

    @Test
    fun preserveUnrelatedT35OtherPayloadsAndSamplesWithoutDynamicData() {
        for (index in 2..7) {
            val other = plus.copyOf().apply { this[index]++ }
            val frame = sei(other + byteArrayOf(5, 7) + t35 + light) + picture
            checkFrame(frame, frame)
        }
        checkFrame(picture, picture)
        val config = nal(32, byteArrayOf(6)) + nal(33, byteArrayOf(7)) + nal(34, byteArrayOf(8))
        val original = config + sei(plus + light)
        assertArrayEquals(config + sei(light), filter.configuration(listOf(original)).single())
        assertArrayEquals(config + sei(plus + light), original)
    }

    @Test
    fun rejectInvalidAnnexBOrTruncatedSeiRatherThanConfirmStaticHdr() {
        for (frame in listOf(
            byteArrayOf(),
            byteArrayOf(1) + picture,
            picture + byteArrayOf(0, 0, 1),
            picture + sei(byteArrayOf(4, 30) + t35),
            sei(byteArrayOf(-1)) + picture,
            nal(39, plus) + picture,
            sei(plus)
        )) {
            assertFalse(filter.strip(ByteBuffer.wrap(frame)))
        }
        assertFalse(filter.strip(ByteBuffer.wrap(picture).asReadOnlyBuffer()))
        checkFrame(sei(plus) + picture, picture)
    }
}
