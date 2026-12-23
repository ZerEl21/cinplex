package dev.cinplex.tv

import org.junit.Assert.assertFalse
import org.junit.Assert.assertTrue
import org.junit.Test

class StartupBufferTest {
    @Test
    fun onlyHeavyFilesStartingFromZero() {
        val video = Video("test.mkv", "", 80_000_000)
        assertTrue(StartupBuffer.applies(video, 0))
        assertFalse(StartupBuffer.applies(video.copy(totalBitRate = 79_999_999), 0))
        assertFalse(StartupBuffer.applies(video.copy(totalBitRate = null), 0))
        assertFalse(StartupBuffer.applies(video, 1000))
    }

    @Test
    fun waitsOnceAndKeepsSeeksFastEvenBackToZero() {
        val startup = StartupBuffer()
        assertTrue(startup.shouldWait(0, 1_000_000, false) { true })
        assertTrue(startup.shouldWait(0, 2_999_999, false) { true })
        assertFalse(startup.shouldWait(0, 3_000_000, false) { true })
        assertFalse(startup.shouldWait(0, 1_000_000, false) { true })
    }

    @Test
    fun neverWaitsAtTheLoadLimitOrDuringRecoveryOrSeek() {
        assertFalse(StartupBuffer().shouldWait(0, 1_000_000, false) { false })
        assertFalse(StartupBuffer().shouldWait(0, 1_000_000, true) { true })
        assertFalse(StartupBuffer().shouldWait(1_200_000_000, 1_000_000, false) { true })
    }
}
