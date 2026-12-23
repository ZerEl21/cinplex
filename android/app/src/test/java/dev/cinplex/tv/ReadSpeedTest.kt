package dev.cinplex.tv

import org.junit.Assert.assertEquals
import org.junit.Assert.assertNull
import org.junit.Test

class ReadSpeedTest {
    @Test
    fun countsPartialReadsBeforeTheTransferFinishes() {
        val meter = ReadSpeed(100)
        meter.received(25_000_000)
        assertNull(meter.sample(5099))
        meter.received(35_000_000)
        assertEquals(96L, meter.sample(5100))
        assertEquals(96L, meter.sample(6000))
        assertEquals(0L, meter.sample(10100))
    }

    @Test
    fun usesActualElapsedTimeAndLongCounters() {
        val meter = ReadSpeed(0)
        repeat(3000) { meter.received(1_000_000) }
        assertEquals(120L, meter.sample(200_000))
        meter.received(150_000_000)
        assertEquals(200L, meter.sample(206_000))
    }
}
