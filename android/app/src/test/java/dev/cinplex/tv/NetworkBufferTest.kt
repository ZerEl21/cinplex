package dev.cinplex.tv

import java.io.ByteArrayInputStream
import java.io.EOFException
import org.junit.Assert.assertArrayEquals
import org.junit.Assert.assertEquals
import org.junit.Assert.assertThrows
import org.junit.Test

class NetworkBufferTest {
    @Test
    fun defaultsAndInvalidSelectionsAreIndependent() {
        val defaults = NetworkBuffer(128, ReadBlock.K128)
        assertEquals(defaults, NetworkBuffer.stored(128, 128, 384))
        assertEquals(defaults, NetworkBuffer.stored(0, -1, 384))
        assertEquals(defaults, NetworkBuffer.stored(Int.MAX_VALUE, Int.MAX_VALUE, 512))
        assertEquals(ReadBlock.M1, NetworkBuffer.stored(-1, 1024, 256).block)
        assertEquals(256, NetworkBuffer.stored(256, 1, 384).targetMiB)
    }

    @Test
    fun heapBudgetProtectsPlaybackEvenWhenRestoringPreferences() {
        for ((heap, max) in listOf(128 to 64, 192 to 128, 256 to 128, 319 to 128, 320 to 256, 384 to 256)) {
            for (size in listOf(128, 256)) {
                for (block in ReadBlock.entries) {
                    val config = NetworkBuffer.stored(size, block.kib, heap)
                    assertEquals(minOf(size, max) * 1024 * 1024, config.targetBytes)
                    assertEquals(block, config.block)
                }
            }
        }
    }

    @Test
    fun smallPlayerReadsShareABlockAndDoNotCrossRanges() {
        val data = ByteArray(1024 * 1024 + 97) { (it * 31).toByte() }
        assertEquals(listOf(128, 256, 512, 1024), ReadBlock.entries.map { it.kib })
        for (block in ReadBlock.entries) {
            val source = data.inputStream()
            val first = block.stream(source)
            assertEquals(0, first.read())
            assertEquals(data.size - block.bytes, source.available())
            assertEquals(31, first.read())
            assertEquals(data.size - block.bytes, source.available())
            first.close()
            val next = block.stream(ByteArrayInputStream(data, 37, data.size - 37))
            assertArrayEquals(data.copyOfRange(37, data.size), next.readBytes())
            assertEquals(-1, next.read())
        }
    }

    @Test
    fun combinesShortTlsReadsAtTheSelectedSizeAfterTheFirstResponse() {
        val data = ByteArray(2 * 1024 * 1024 + 4096 + 13) { (it * 17).toByte() }
        for (block in ReadBlock.entries) {
            val source = object : ByteArrayInputStream(data) {
                override fun read(buffer: ByteArray, offset: Int, length: Int): Int =
                    super.read(buffer, offset, minOf(4096, length))
            }
            val stream = block.stream(source)
            val output = ByteArray(data.size)
            assertEquals(4096, stream.read(output))
            assertEquals(1L, stream.reads)
            var offset = 4096
            while (offset + block.bytes <= data.size) {
                assertEquals(block.bytes, stream.read(output, offset, data.size - offset))
                offset += block.bytes
            }
            assertEquals(13, stream.read(output, offset, data.size - offset))
            assertEquals(-1, stream.read())
            assertEquals(2L + 2048 / block.kib, stream.blocks)
            assertEquals(514L, stream.reads)
            assertArrayEquals(data, output)
        }
    }

    @Test
    fun partialBlockBeforeAnInterruptedDownloadIsNotDiscarded() {
        val source = object : ByteArrayInputStream(byteArrayOf(1, 2, 3, 4)) {
            override fun read(buffer: ByteArray, offset: Int, length: Int): Int {
                if (pos == 4) throw EOFException()
                return super.read(buffer, offset, minOf(2, length))
            }
        }
        val stream = ReadBlock.M1.stream(source)
        val output = ByteArray(4)
        assertEquals(2, stream.read(output))
        assertEquals(2, stream.read(output, 2, 2))
        assertArrayEquals(byteArrayOf(1, 2, 3, 4), output)
        assertThrows(EOFException::class.java) { stream.read() }
    }

    @Test
    fun shortReadIsAvailableBeforeTheRestOfTheBlock() {
        val source = object : ByteArrayInputStream(byteArrayOf(3, 5, 7)) {
            override fun read(buffer: ByteArray, offset: Int, length: Int): Int {
                if (pos > 0) throw EOFException()
                return super.read(buffer, offset, length)
            }
        }
        val stream = ReadBlock.M1.stream(source)
        val output = ByteArray(5)
        assertEquals(3, stream.read(output, 1, 4))
        assertArrayEquals(byteArrayOf(0, 3, 5, 7, 0), output)
        assertThrows(EOFException::class.java) { stream.read() }
    }
}
