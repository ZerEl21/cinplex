package dev.cinplex.tv

import java.io.DataInputStream
import java.io.IOException
import org.junit.Assert.assertArrayEquals
import org.junit.Assert.assertEquals
import org.junit.Assert.assertFalse
import org.junit.Assert.assertThrows
import org.junit.Assert.assertTrue
import org.junit.Test

class M2tsTest {
    private val ts = ByteArray(188 * 12) { if (it % 188 == 0) 0x47 else it.toByte() }
    private val source = ByteArray(192 * 12).also { raw ->
        repeat(12) { ts.copyInto(raw, it * 192 + 4, it * 188, it * 188 + 188) }
    }

    @Test
    fun arbitraryRangesRecoverExactlyTheOriginalTs() {
        assertTrue(M2ts.matches(source))
        assertFalse(M2ts.matches(ts))
        for (start in listOf(0, 1, 187, 188, 189, 850, ts.lastIndex)) {
            for (limit in listOf(1L, 188L, 200L, 9999L, null)) {
                val adapter = M2ts(start.toLong(), limit)
                val from = adapter.start.toInt()
                val available = minOf(source.size - from, adapter.size?.toInt() ?: source.size)
                val input = DataInputStream(source.inputStream(from, available))
                val actual = ByteArray(adapter.available(available.toLong()).toInt())
                var cursor = 0
                while (cursor < actual.size) {
                    cursor += adapter.read(input, actual, cursor, minOf(71, actual.size - cursor))
                }
                assertArrayEquals(ts.copyOfRange(start, minOf(ts.size, start + (limit?.toInt() ?: ts.size))), actual)
            }
        }
    }

    @Test
    fun largeOffsetsAndDamagedPackets() {
        assertEquals(192_000_000_000L, M2ts(188_000_000_001L, 200).start)
        assertThrows(IOException::class.java) { M2ts(Long.MAX_VALUE, null) }
        assertThrows(IOException::class.java) { M2ts(0, null).available(191) }
        source[196] = 0
        assertThrows(IOException::class.java) {
            M2ts(0, null).read(DataInputStream(source.inputStream()), ByteArray(189), 0, 189)
        }
    }
}
