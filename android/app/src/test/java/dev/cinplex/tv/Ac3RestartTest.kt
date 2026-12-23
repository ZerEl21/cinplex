package dev.cinplex.tv

import org.junit.Assert.assertFalse
import org.junit.Assert.assertTrue
import org.junit.Test

class Ac3RestartTest {
    private val restart = Ac3Restart()

    @Test
    fun onlyFirstBufferAfterFlushCanWaitForRelease() {
        assertFalse(restart.shouldWait(700, true))
        restart.flush(1000)
        assertTrue(restart.shouldWait(1020, true))
        assertTrue(restart.shouldWait(1033, false))
        assertFalse(restart.shouldWait(1100, false))
        assertFalse(restart.shouldWait(1105, true))
    }

    @Test
    fun releaseCannotBlockPlaybackAndLaterSeekGetsItsOwnDeadline() {
        restart.flush(1000)
        assertTrue(restart.shouldWait(1149, true))
        assertFalse(restart.shouldWait(1150, true))
        restart.flush(1200)
        assertTrue(restart.shouldWait(1201, true))
        assertFalse(restart.shouldWait(1600, true))
    }
}
