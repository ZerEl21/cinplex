package dev.cinplex.tv

import org.junit.Assert.assertArrayEquals
import org.junit.Assert.assertEquals
import org.junit.Assert.assertTrue
import org.junit.Test

class PgsSectionsTest {
    private val reader = PgsSections()
    private val samples = mutableListOf<Pair<Long, ByteArray>>()
    private val composition = byteArrayOf(0x16, 0, 2, 1, 0)
    private val end = byteArrayOf(0x80.toByte(), 0, 0)

    private fun feed(pts: Long, bytes: ByteArray) {
        reader.consume(bytes, 0, bytes.size, pts) { time, data, size -> samples.add(time to data.copyOf(size)) }
    }

    @Test
    fun severalPacketsAndLargePictureKeepTheCompositionTimestamp() {
        val picture = byteArrayOf(0x15, 0x90.toByte(), 0) + ByteArray(0x9000) { it.toByte() }
        val bytes = composition + picture + end
        for (i in bytes.indices step 2) {
            val pts = if (i == 0) 61_270_000L else 61_209_000L
            reader.consume(bytes, i, minOf(2, bytes.size - i), pts) { time, data, size ->
                samples.add(time to data.copyOf(size))
            }
        }
        assertEquals(61_270_000L, samples.single().first)
        assertArrayEquals(bytes, samples.single().second)
    }

    @Test
    fun seekAndNextCompositionDiscardIncompleteSubtitle() {
        feed(0, composition)
        reader.reset()
        feed(1, end)
        feed(-1, composition + end)
        assertTrue(samples.isEmpty())
        feed(2, composition)
        feed(3, composition + end + composition + end)
        assertEquals(listOf(3L, 3L), samples.map { it.first })
        assertArrayEquals(composition + end, samples.first().second)
    }
}
