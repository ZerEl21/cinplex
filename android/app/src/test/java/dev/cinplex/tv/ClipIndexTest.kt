package dev.cinplex.tv

import java.nio.ByteBuffer
import org.junit.Assert.assertEquals
import org.junit.Assert.assertFalse
import org.junit.Assert.assertNull
import org.junit.Assert.assertTrue
import org.junit.Test

class ClipIndexTest {
    private val start = 27_000_000
    private val offset = -599_920_000L

    private fun index(
        video: List<Pair<Int, Int>> = listOf(0 to 8, 1 to 200, 2 to 400, 3 to 600),
        extra: List<Pair<Int, Int>> = emptyList()
    ): ByteArray {
        val data = ByteBuffer.allocate(24 + (video.size + extra.size) * 8)
        data.put("CPI1".toByteArray()).putInt(1000).putInt(start).putInt(start + 450_000)
        data.putInt(video.size).putInt(extra.size)
        for ((second, packet) in video + extra) {
            data.putInt((start + second * 45_000) and -256).putInt(packet)
        }
        return data.array()
    }

    @Test
    fun usesActualClockOffsetAndConservativeQuantizationAtEverySeek() {
        val entries = checkNotNull(ClipIndex.decode(index(), false))
        assertEquals(188_000L, entries.tsLength)
        assertTrue(entries.supports(10_000_000))
        assertFalse(entries.supports(30_000_000))
        assertNull(entries.point(1_100_000, Long.MIN_VALUE + 1))
        assertNull(entries.point(1_100_000, -100_000_000))
        assertEquals(0L, entries.point(40_000, offset)?.packet)
        assertEquals(8L, entries.point(1_050_000, offset)?.packet)
        assertEquals(200L, entries.point(1_050_000, -600_000_000)?.packet)
        val boundary = (((start + 45_000) and -256) + 256) * 1000L
        val firstSafeUs = (boundary + 44) / 45 + offset
        assertEquals(8L, entries.point(firstSafeUs - 1, offset)?.packet)
        assertEquals(200L, entries.point(firstSafeUs, offset)?.packet)
        assertEquals(600 * 188L, entries.point(3_500_000, offset)?.position)
        assertEquals(8L, entries.point(500_000, offset)?.packet)
        assertNull(entries.point(9_000_000, offset))
    }

    @Test
    fun matchesLayersByTimestampAndKeepsSingleLayerIndependent() {
        val bytes = index(extra = listOf(0 to 10, 2 to 389, 3 to 630))
        val paired = checkNotNull(ClipIndex.decode(bytes, true))
        assertEquals(8L, paired.point(1_500_000, offset)?.packet)
        val el = checkNotNull(paired.point(2_500_000, offset))
        assertEquals(0x1015, el.pid)
        assertEquals(389 * 192L, M2ts(el.position, null).start)
        assertEquals(600L, paired.point(3_500_000, offset)?.packet)
        assertEquals(400L, ClipIndex.decode(bytes, false)?.point(2_500_000, offset)?.packet)
        assertNull(ClipIndex.decode(index(), true))
        assertNull(ClipIndex.decode(index(extra = listOf(4 to 500)), true))
        assertNull(ClipIndex.decode(index(extra = listOf(0 to 8)), true))
    }

    @Test
    fun malformedOrTruncatedResponsesDoNotBecomeSeekMaps() {
        val bytes = index()
        for (size in 0 until bytes.size) assertNull(ClipIndex.decode(bytes.copyOf(size), false))
        for ((at, value) in listOf(0 to 0, 4 to 600, 8 to start + 500, 16 to -1, 20 to Int.MAX_VALUE, 24 to start)) {
            val copy = bytes.copyOf()
            ByteBuffer.wrap(copy).putInt(at, value)
            assertNull(ClipIndex.decode(copy, false))
        }
        assertNull(ClipIndex.decode(index(listOf(0 to 50, 1 to 50)), false))
        assertNull(ClipIndex.decode(index(listOf(1 to 10, 0 to 50)), false))
        assertNull(ClipIndex.decode(index(listOf(0 to 10, 10 to 50, 11 to 60)), false))
    }

    @Test
    fun validatesPesPidAndPtsIncludingHighBit() {
        val pts = 0x1abcd1234L
        val packet = byteArrayOf(
            0x47, 0x50, 0x11, 0x30, 1, 0x40, 0, 0, 1, 0xe0.toByte(), 0, 0, 0x80.toByte(), 0x80.toByte(), 5,
            (0x21 or ((pts shr 29).toInt() and 14)).toByte(), (pts shr 22).toByte(),
            ((pts shr 14) or 1).toByte(), (pts shr 7).toByte(), ((pts shl 1) or 1).toByte()
        ).copyOf(188)
        val point = ClipIndex.Point(pts shr 9 shl 8, 32, 0x1011)
        assertTrue(point.matches(packet))
        assertFalse(ClipIndex.Point(point.time45 - 256, 32, 0x1011).matches(packet))
        assertFalse(ClipIndex.Point(point.time45, 32, 0x1015).matches(packet))
        packet[4] = -1
        assertFalse(point.matches(packet))
    }
}
