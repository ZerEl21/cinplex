package dev.cinplex.tv

import org.junit.Assert.assertEquals
import org.junit.Assert.assertTrue
import org.junit.Test

class DtsFramesTest {
    private val frames = DtsFrames()
    private val samples = mutableListOf<Triple<Long, Int, Int>>()

    private fun send(time: Long, size: Int, extension: Boolean = false) {
        frames.push(time, size, extension) { pts, bytes, trailing -> samples.add(Triple(pts, bytes, trailing)) }
    }

    @Test
    fun oneAudioFrameForEachPairOfCoreAndExtensionPackets() {
        send(0, 2012)
        send(0, 2188, true)
        send(10667, 2012)
        send(10667, 2084, true)
        assertEquals(listOf(Triple(0L, 4200, 0), Triple(10667L, 4096, 0)), samples)
    }

    @Test
    fun seekDropsPendingBytesAndDifferentTimesStaySeparate() {
        send(1000, 700)
        frames.reset()
        send(1000, 3000, true)
        send(1000, 1200)
        assertTrue(samples.isEmpty())
        send(2000, 1024)
        send(2000, 3000, true)
        assertEquals(listOf(Triple(1000L, 1200, 1024), Triple(2000L, 4024, 0)), samples)
    }
}
