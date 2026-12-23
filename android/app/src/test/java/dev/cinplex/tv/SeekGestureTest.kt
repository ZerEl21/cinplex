package dev.cinplex.tv

import org.junit.Assert.assertEquals
import org.junit.Assert.assertNull
import org.junit.Test

class SeekGestureTest {
    private val seek = SeekGesture()

    @Test
    fun focusedTimelineAdvancesByFiveMinutesAtATimeAndCommitsOnce() {
        assertEquals(320_000L, seek.press(1, 0, 20_000, 1_000_000, timeline = true))
        assertEquals(620_000L, seek.preview(750))
        assertEquals(920_000L, seek.release(1, 1500))
        assertNull(seek.release(1, 1500))
        assertEquals(0L, seek.press(-1, 2000, 20_000, 1_000_000, timeline = true))
        seek.cancel()
        assertEquals(10_000L, seek.press(-1, 2200, 20_000, 1_000_000))
    }

    @Test
    fun tapSeeksOnceInEitherDirection() {
        for (sign in listOf(1, -1)) {
            seek.press(sign, 0, 30_000, 120_000)
            assertEquals(30_000L + sign * 10_000, seek.release(sign, 90))
            assertNull(seek.release(sign, 90))
        }
    }

    @Test
    fun holdingUsesOriginalPositionAndCommitsOnlyOnRelease() {
        for (ms in 0L..7300 step 100) {
            seek.press(1, ms, 12_000 + ms, 2_000_000)
        }
        assertEquals(1_212_000L, seek.release(1, 7350))
        assertNull(seek.release(1, 7350))
    }

    @Test
    fun holdWithoutRepeatEventsMovesPreviewAndSeeksOnce() {
        seek.press(-1, 1000, 1_230_000, 1_350_000)
        assertEquals(1_170_000L, seek.preview(2500))
        assertEquals(30_000L, seek.release(-1, 8350))
        assertNull(seek.preview(8400))
        assertNull(seek.release(-1, 8400))
    }

    @Test
    fun respectsBoundsAndUnknownDuration() {
        assertNull(seek.press(1, 0, 0, -1))
        assertNull(seek.release(1, 50))
        assertEquals(0L, seek.press(-1, 0, 2000, 60_000))
        assertEquals(60_000L, seek.press(1, 0, 59_000, 60_000))
    }

    @Test
    fun canceledOrSupersededPressCannotSeek() {
        seek.press(-1, 0, 1000, 60_000)
        seek.press(1, 100, 1000, 60_000)
        assertNull(seek.release(-1, 120))
        seek.cancel()
        assertNull(seek.release(1, 200))
    }
}
