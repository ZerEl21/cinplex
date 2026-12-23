package dev.cinplex.tv

import org.junit.Assert.assertEquals
import org.junit.Assert.assertFalse
import org.junit.Assert.assertNull
import org.junit.Assert.assertSame
import org.junit.Assert.assertTrue
import org.junit.Test

class HdrOutputTest {
    private val options = HdrOptions(HdrMode.HDR10, DvPath.COMPATIBLE)
    private val change = HdrChange(HdrMode.HDR10, HdrMode.AUTO, 11_645, 0, resetOutput = true)

    @Test
    fun requireNewScreenAndRendererAfterBlackoutBeforePreparingOnce() {
        val output = HdrOutput()
        val old = Any()
        val screen = Any()
        output.attached(old)
        assertSame(change, change.advance(1_499, connected = true))
        val waiting = change.advance(1_500, connected = true)
        assertEquals(HdrPhase.SURFACE, waiting.phase)
        assertFalse(waiting.confirmed(options, HdrMode.HDR10, true, true))
        assertSame(waiting, waiting.advance(1_550, output.connected(null)))
        assertSame(waiting, waiting.advance(1_600, output.connected(screen)))
        output.attached(screen)
        val prepared = waiting.advance(1_650, output.connected(screen))
        assertEquals(HdrPhase.PLAYBACK, prepared.phase)
        assertSame(prepared, prepared.advance(1_700, connected = true))
        assertEquals(11_645L, prepared.position)
        assertFalse(prepared.timedOut(13_649))
        assertTrue(prepared.timedOut(13_650))
    }

    @Test
    fun staleSurfaceOrFrameCannotConfirmCurrentDecoder() {
        val output = HdrOutput()
        val old = Any()
        val screen = Any()
        output.attached(old)
        output.initialized(20)
        assertTrue(output.accepts(old, old, 400))
        output.reset()
        assertFalse(output.accepts(old, old, 401))
        output.attached(screen)
        assertFalse(output.accepts(screen, screen, 2_500))
        output.initialized(2_501)
        assertFalse(output.accepts(screen, screen, 2_500))
        assertFalse(output.accepts(screen, old, 2_502))
        assertFalse(output.accepts(old, screen, 2_502))
        assertTrue(output.accepts(screen, screen, 2_502))
        output.attached(null)
        assertFalse(output.connected(null))
        assertFalse(output.accepts(screen, screen, 2_503))
    }

    @Test
    fun missingSurfaceDoesNotWaitForeverOrBypassResetOnRollback() {
        val waiting = change.advance(1_700, false)
        assertFalse(waiting.timedOut(4_699))
        assertTrue(waiting.timedOut(4_700))
        val back = requireNotNull(waiting.retry(4_700))
        assertEquals(HdrPhase.RESET, back.phase)
        assertEquals(HdrMode.AUTO, back.choice)
        assertTrue(back.rollback)
        assertEquals(change.position, back.position)
        assertSame(back, back.advance(6_199, true))
        assertNull(back.advance(6_200, false).retry(9_200))
    }

    @Test
    fun pausedReadyDoesNotReplaceFirstFrameAndRollbackCanFinishLate() {
        val prepared = change.advance(1_500, false).advance(1_718, true)
        val seek = SeekCheck(prepared.position)
        assertEquals(SeekCheck.Action.CONFIRM, seek.sample(2_468, 11_645, true, false, true, false, 3_161))
        assertFalse(prepared.confirmed(options, HdrMode.HDR10, false, true))
        val back = requireNotNull(prepared.retry(13_718)).advance(15_218, false).advance(15_436, true)
        // На Xiaomi первый кадр при откате пришёл через 12 384 мс от команды.
        assertFalse(back.timedOut(13_718 + 12_384L))
        assertTrue(back.timedOut(27_436))
        val late = back.copy(phase = HdrPhase.LATE)
        assertNull(late.retry(27_437))
        assertFalse(late.confirmed(options, HdrMode.DV, true, false))
        assertFalse(late.confirmed(options, HdrMode.HDR10, true, true))
        assertTrue(late.confirmed(options, HdrMode.DV, true, true))
    }
}
