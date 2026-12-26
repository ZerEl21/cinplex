package dev.cinplex.tv

import dev.cinplex.tv.SeekCheck.Action
import org.junit.Assert.assertEquals
import org.junit.Assert.assertFalse
import org.junit.Assert.assertTrue
import org.junit.Test

class SeekCheckTest {
    private var seek = SeekCheck(148_579)

    private fun playing(now: Long, position: Long) = seek.sample(
        now,
        position,
        ready = true,
        playing = true,
        paused = false,
        audioBlocked = false,
        bufferedMs = 50_000
    )

    private fun buffering(now: Long, pos: Long = 148_000, buffer: Long = 50_000, blocked: Boolean = true) = seek.sample(
        now,
        pos,
        ready = false,
        playing = false,
        paused = false,
        audioBlocked = blocked,
        bufferedMs = buffer
    )

    @Test
    fun shortReadyOnXiaomiDoesNotPublishNewPositionOrMarkWatched() {
        val sent = mutableListOf<WatchUpdate>()
        val tracker = WatchTracker(WatchSession(11, "session", 60_000)) { sent += it }
        tracker.sample(68_000, 160_000, ready = true, playing = true)
        tracker.seek()
        for (elapsed in listOf(0L, 79L, 97L)) {
            val position = 148_000 + elapsed
            val confirmed = playing(elapsed, position) == Action.CONFIRM
            tracker.sample(position, 160_000, ready = confirmed, playing = true)
        }
        assertEquals(Action.WAIT, buffering(100))
        assertEquals(Action.WAIT, buffering(2099))
        assertEquals(Action.RECOVER, buffering(2100))
        seek = seek.retry()
        assertEquals(Action.WAIT, buffering(2200))
        assertEquals(Action.STALLED, buffering(4200))
        assertEquals(Action.STALLED, buffering(9000))
        tracker.finish(ended = false, failed = false)
        assertEquals(68_000L, sent.single().positionMs)
        assertEquals("stop", sent.single().event)
    }

    @Test
    fun recoveryRequiresContinuousAudioStallWithDataAfterReady() {
        assertEquals(Action.WAIT, buffering(0))
        assertEquals(Action.WAIT, buffering(10_000))
        assertEquals(Action.WAIT, playing(10_100, 148_000))
        assertEquals(Action.WAIT, buffering(10_200))
        assertEquals(Action.WAIT, buffering(15_000, buffer = 2999))
        assertEquals(Action.WAIT, buffering(20_000))
        assertEquals(Action.WAIT, buffering(23_000, blocked = false))
        assertEquals(Action.WAIT, buffering(27_000))
        assertEquals(Action.WAIT, buffering(29_000, pos = 148_020))
        assertEquals(Action.RECOVER, buffering(31_000, pos = 148_020))
        assertEquals(Action.WAIT, playing(31_050, 148_021))
        assertEquals(Action.CONFIRM, playing(31_400, 148_371))
    }

    @Test
    fun pauseInterruptsStallAndPausedSeekConfirmsWithoutAutoplay() {
        playing(0, 148_000)
        buffering(100)
        assertEquals(Action.WAIT, seek.sample(3000, 148_000, false, false, true, true, 50_000))
        assertEquals(Action.WAIT, buffering(4000))
        assertEquals(Action.CONFIRM, seek.sample(4100, 148_000, true, false, true, false, 50_000))
    }

    @Test
    fun audioClockJumpCannotConfirmOrMoveTheRetryTarget() {
        assertEquals(Action.WAIT, playing(599, 148_579))
        assertEquals(Action.WAIT, playing(613, 149_440))
        assertEquals(Action.WAIT, playing(1000, 149_568))
        assertEquals(148_579L, seek.retryPosition(149_568))
        assertEquals(148_580L, seek.retryPosition(148_579))
    }

    @Test
    fun mustSeeBothRealTimeAndContinuousMovement() {
        assertEquals(Action.WAIT, playing(0, 10_000))
        assertEquals(Action.WAIT, playing(50, 11_000))
        assertEquals(Action.WAIT, playing(100, 9000))
        assertEquals(Action.WAIT, playing(800, 9000))
        assertEquals(Action.CONFIRM, playing(1200, 9400))
    }

    @Test
    fun readyWithAClockJumpAndFrozenPositionRetriesOriginalTargetOnce() {
        fun sample(now: Long, position: Long, buffer: Long = 16_000) =
            seek.sample(now, position, true, true, false, false, buffer, watchReady = true)
        // Короткое попадание в буфер, скачок часов и обе дорожки готовы.
        assertEquals(Action.WAIT, sample(180, 149_300, 5400))
        assertEquals(Action.WAIT, sample(770, 150_400, 6600))
        assertEquals(Action.WAIT, sample(1770, 150_400, 11_000))
        assertEquals(1000L, seek.stoppedMs)
        assertEquals(Action.WAIT, sample(2769, 150_400))
        assertEquals(Action.RECOVER, sample(2770, 150_400))
        assertEquals(148_579L, seek.retryPosition(150_400))
        seek = seek.retry()
        assertEquals(Action.WAIT, sample(3200, 148_579))
        assertEquals(Action.STALLED, sample(5200, 148_579))
        assertEquals(Action.STALLED, sample(7800, 148_579))
        assertEquals(Action.CONFIRM, sample(8150, 148_929))
    }

    @Test
    fun readyWatchRequiresFrameUninterruptedPlayAndEnoughData() {
        fun sample(now: Long, frame: Boolean = true, playing: Boolean = true, buffer: Long = 3000) =
            seek.sample(now, 148_579, true, playing, false, false, buffer, watchReady = frame)
        assertEquals(Action.WAIT, sample(0))
        assertEquals(Action.WAIT, sample(2100, frame = false))
        assertEquals(Action.WAIT, sample(5100))
        assertEquals(Action.WAIT, sample(8100, buffer = 2999))
        assertEquals(Action.WAIT, sample(11100))
        assertEquals(Action.WAIT, sample(14100, playing = false))
        assertEquals(Action.WAIT, sample(17100))
        assertEquals(Action.WAIT, sample(19099))
        assertEquals(Action.RECOVER, sample(19100))
        // Новое состояние между колбэком и опросом отменяет отложенный повтор.
        assertEquals(Action.WAIT, sample(19101, playing = false))
        assertEquals(Action.CONFIRM, seek.sample(19102, 148_579, true, false, true, false, 3000, true))
    }

    @Test
    fun movementConfirmsRetryOnlyAfterNewClockAdvancesAndKeepsWatchPositionUntilThen() {
        val tracker = WatchTracker(WatchSession(12, "session", 60_000)) {}
        tracker.seek()
        fun sample(now: Long, pos: Long): Action {
            val action = seek.sample(now, pos, true, true, false, false, 6000, watchReady = true)
            tracker.sample(pos, 160_000, ready = action == Action.CONFIRM, playing = true)
            return action
        }
        assertEquals(Action.WAIT, sample(0, 148_579))
        assertEquals(Action.WAIT, sample(150, 148_890))
        assertEquals(Action.WAIT, sample(500, 148_890))
        assertEquals(Action.RECOVER, sample(2150, 148_890))
        seek = seek.retry()
        assertEquals(Action.WAIT, sample(2400, 148_579))
        assertEquals(Action.WAIT, sample(2699, 148_878))
        assertEquals(60_000L, tracker.position)
        assertEquals(Action.CONFIRM, sample(2700, 148_879))
        assertEquals(148_879L, tracker.position)
    }

    @Test
    fun reducedThresholdIsOnlyForAnExplicitSeekAtNormalSpeed() {
        for (threshold in listOf(300, 500, 1000)) {
            val buffer = SeekBuffer(threshold)
            val limit = threshold * 1000L
            assertFalse(buffer.canResume(limit, false, 1f))
            buffer.pending = true
            assertFalse(buffer.canResume(limit - 1, false, 1f))
            assertEquals(threshold < 1000, buffer.canResume(limit, false, 1f))
            assertFalse(buffer.canResume(limit, true, 1f))
            assertFalse(buffer.canResume(limit, false, 2f))
            buffer.pending = false
            assertFalse(buffer.canResume(limit, false, 1f))
        }
    }

    @Test
    fun nextSeekHasIndependentTimingAndRecovery() {
        repeat(2) {
            val attempt = SeekCheck(1000)
            attempt.sample(0, 1000, true, true, false, false, 10_000)
            attempt.sample(90, 1010, false, false, false, true, 10_000)
            assertTrue(attempt.sample(2100, 1010, false, false, false, true, 10_000) == Action.RECOVER)
        }
    }
}
