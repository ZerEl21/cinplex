package dev.cinplex.tv

import androidx.media3.common.MimeTypes
import org.junit.Assert.assertEquals
import org.junit.Assert.assertFalse
import org.junit.Assert.assertTrue
import org.junit.Test

class Ac3RestartTest {
    private val restart = Ac3Restart()

    @Test
    fun onlyDirectAc3CanWaitAfterFlush() {
        val formats = listOf(
            null,
            MimeTypes.AUDIO_RAW,
            MimeTypes.AUDIO_E_AC3,
            MimeTypes.AUDIO_E_AC3_JOC,
            MimeTypes.AUDIO_DTS,
            MimeTypes.AUDIO_TRUEHD,
            MimeTypes.AUDIO_AAC
        )
        for (format in formats) {
            restart.configure(format)
            restart.flush(1000)
            assertFalse(format, restart.pending)
            assertFalse(format, restart.shouldWait(1001, true))
        }
    }

    @Test
    fun sameFormatKeepsDeadlineAndPcmFallbackCancelsIt() {
        restart.configure(MimeTypes.AUDIO_AC3)
        restart.flush(1000)
        restart.configure(MimeTypes.AUDIO_AC3)
        assertEquals(1000L, restart.flushedAt)
        assertTrue(restart.shouldWait(1030, false))
        restart.configure(MimeTypes.AUDIO_RAW)
        assertFalse(restart.pending)
        restart.configure(MimeTypes.AUDIO_AC3)
        assertFalse(restart.shouldWait(1050, true))
        restart.flush(1060)
        assertTrue(restart.shouldWait(1159, false))
        assertFalse(restart.shouldWait(1160, false))
    }

    @Test
    fun onlyFirstBufferAfterFlushCanWaitForRelease() {
        restart.configure(MimeTypes.AUDIO_AC3)
        assertFalse(restart.shouldWait(700, true))
        restart.flush(1000)
        assertTrue(restart.shouldWait(1020, true))
        assertTrue(restart.shouldWait(1033, false))
        assertFalse(restart.shouldWait(1100, false))
        assertFalse(restart.shouldWait(1105, true))
    }

    @Test
    fun releaseCannotBlockPlaybackAndLaterSeekGetsItsOwnDeadline() {
        restart.configure(MimeTypes.AUDIO_AC3)
        restart.flush(1000)
        assertTrue(restart.shouldWait(1149, true))
        assertFalse(restart.shouldWait(1150, true))
        restart.flush(1200)
        assertTrue(restart.shouldWait(1201, true))
        assertFalse(restart.shouldWait(1600, true))
    }
}
