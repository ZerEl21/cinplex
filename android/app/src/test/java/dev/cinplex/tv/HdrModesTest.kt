package dev.cinplex.tv

import org.junit.Assert.assertEquals
import org.junit.Assert.assertFalse
import org.junit.Assert.assertNull
import org.junit.Assert.assertTrue
import org.junit.Test

class HdrModesTest {
    private val movie = Analysis(
        false, 14_132_160L, "HEVC", 3840, 2160, emptyList(), emptyList(),
        pq = true, hdr10 = true, dolbyVision = true, dvProfile = 7
    )
    private val options = HdrOptions(HdrMode.HDR10)
    private val change = HdrChange(HdrMode.HDR10, HdrMode.AUTO, 120_000L, 500L)

    @Test
    fun requireFinalHevcProfileSevenAndCompatibleBaseForKnownLayer() {
        val fel = movie.copy(dvLayer = "FEL")
        assertEquals(Dv7Layer.FEL, fel.confirmedDv7)
        assertEquals(Dv7Layer.MEL, movie.copy(dvLayer = "MEL").confirmedDv7)
        for (other in listOf(
            movie, fel.copy(dvLayer = "unknown"), fel.copy(dvProfile = 8),
            fel.copy(dvProfile = 5), fel.copy(preliminary = true), fel.copy(codec = "AV1"),
            fel.copy(pq = false), fel.copy(hdr10 = false), fel.copy(dolbyVision = false)
        )) {
            assertNull(other.confirmedDv7)
        }
    }

    @Test
    fun markOnlyConvertedFramesAndKeepDecoderModeSeparateFromExpectedXiaomiSignal() {
        val original = HdrStream(HdrMode.DV, DvPath.ORIGINAL)
        val converted = HdrStream(HdrMode.DV, DvPath.COMPATIBLE)
        val xiaomi = HdrStream(HdrMode.DV, DvPath.XIAOMI_FEL)
        assertEquals("Dolby Vision", original.badge)
        assertEquals("Dolby Vision (совместимость)", converted.badge)
        assertEquals("HDR10", xiaomi.badge)
        assertEquals(HdrMode.DV, xiaomi.mode)
        assertTrue(xiaomi.description.contains("7 FEL"))
        assertEquals("HDR10", HdrStream(HdrMode.HDR10).badge)
        val compatible = HdrOptions(HdrMode.HDR10, DvPath.COMPATIBLE)
        assertEquals("Dolby Vision 8.1 · совместимость", compatible.autoLabel)
        assertEquals("Dolby Vision 7 · оригинал", HdrOptions(HdrMode.HDR10, DvPath.XIAOMI_FEL).autoLabel)
        assertEquals(HdrMode.DV, compatible.resolve(HdrMode.AUTO))
        assertEquals(HdrMode.HDR10, compatible.resolve(HdrMode.HDR10))
        assertEquals(HdrTransition.KEEP, compatible.transition(HdrMode.AUTO, converted.mode, true))
        assertEquals(HdrTransition.RESET_OUTPUT, options.transition(HdrMode.HDR10, xiaomi.mode, true))
    }

    @Test
    fun failedConversionCanOnlyReturnToBaseOnceWithoutOfferingBrokenDv() {
        val base = HdrOptions(HdrMode.HDR10, null)
        assertTrue(base.modes.isEmpty())
        assertEquals(HdrMode.HDR10, base.resolve(HdrMode.AUTO))
        assertEquals(HdrMode.HDR10, base.resolve(HdrMode.DV))
        val fallback = change.copy(rollback = true, forceBase = true)
        assertFalse(fallback.confirmed(base, HdrMode.DV, true, true))
        assertFalse(fallback.confirmed(base, HdrMode.HDR10, false, true))
        assertTrue(fallback.confirmed(base, HdrMode.HDR10, true, true))
        assertNull(fallback.retry(15_000))
    }

    @Test
    fun onlyCompatibleBaseAndMatchingSelectedProfileAllowSwitch() {
        assertEquals(HdrMode.HDR10, movie.baseMode(7, true, false, false))
        assertEquals(HdrMode.HDR10, movie.copy(dvProfile = 8).baseMode(8, true, false, false))
        assertNull(movie.baseMode(8, true, false, false))
        assertNull(movie.baseMode(7, false, false, false))
        assertNull(movie.copy(dvProfile = 5).baseMode(5, true, false, false))
        for (invalid in listOf(
            movie.copy(dolbyVision = false),
            movie.copy(dvProfile = null),
            movie.copy(pq = false),
            movie.copy(hdr10 = false),
            movie.copy(dvProfile = 8, pq = false, hdr10 = false)
        )) {
            assertNull(invalid.baseMode(invalid.dvProfile ?: 7, true, true, true))
        }
    }

    @Test
    fun oneHevcRouteEvenWithDynamicMetadata() {
        val plus = movie.copy(hdr10Plus = true)
        assertEquals(HdrMode.HDR10, movie.baseMode(7, true, true, true))
        assertEquals(HdrMode.HDR10_PLUS, plus.baseMode(7, true, true, true))
        assertEquals(HdrMode.HDR10, plus.baseMode(7, true, false, true))
        assertNull(plus.baseMode(7, true, true, false))
        assertEquals(
            listOf(HdrMode.AUTO, HdrMode.DV, HdrMode.HDR10_PLUS),
            HdrOptions(HdrMode.HDR10_PLUS).modes
        )
    }

    @Test
    fun preferDvUnlessCompatibleAlternativeIsSaved() {
        assertEquals(HdrMode.DV, options.resolve(HdrMode.AUTO))
        assertEquals(HdrMode.DV, options.resolve(HdrMode.DV))
        assertEquals(HdrMode.DV, options.resolve(HdrMode.HDR10_PLUS))
        assertEquals(HdrMode.HDR10, options.resolve(HdrMode.stored("HDR10")))
        assertEquals(HdrMode.AUTO, HdrMode.stored("unknown"))
        assertEquals(HdrMode.AUTO, HdrMode.stored(null))
    }

    @Test
    fun xiaomiRecreatesOutputBothWaysIncludingReturnToAutoAndRollback() {
        for (base in listOf(HdrMode.HDR10, HdrMode.HDR10_PLUS)) {
            val modes = HdrOptions(base)
            assertEquals(HdrTransition.RESET_OUTPUT, modes.transition(base, HdrMode.DV, true))
            for (choice in listOf(HdrMode.DV, HdrMode.AUTO)) {
                assertEquals(HdrTransition.RESET_OUTPUT, modes.transition(choice, base, true))
                assertEquals(HdrTransition.KEEP, modes.transition(choice, HdrMode.DV, true))
                assertEquals(HdrTransition.RESET_DECODER, modes.transition(choice, base, false))
            }
            assertEquals(HdrTransition.KEEP, modes.transition(base, base, true))
        }
        assertTrue(requireNotNull(change.copy(resetOutput = true).retry(5_000)).resetOutput)
    }

    @Test
    fun rejectFallbackDecoderOrUnconfirmedPosition() {
        assertFalse(change.confirmed(options, HdrMode.DV, true, true))
        assertFalse(change.confirmed(options, HdrMode.HDR10, false, true))
        assertFalse(change.confirmed(options, HdrMode.HDR10, true, false))
        assertTrue(change.confirmed(options, HdrMode.HDR10, true, true))
        assertTrue(change.copy(choice = HdrMode.AUTO).confirmed(options, HdrMode.DV, true, true))
        assertFalse(change.confirmed(HdrOptions(HdrMode.HDR10_PLUS), HdrMode.HDR10_PLUS, true, true))
    }

    @Test
    fun rollbackHasItsOwnDeadlineAndRestoresExplicitChoice() {
        val backToDv = change.copy(choice = HdrMode.AUTO, previous = HdrMode.HDR10)
        assertFalse(backToDv.timedOut(12_499))
        assertTrue(backToDv.timedOut(12_500))
        val retry = requireNotNull(backToDv.retry(12_500))
        assertFalse(retry.timedOut(12_501))
        assertEquals(HdrMode.HDR10, retry.choice)
        assertTrue(retry.confirmed(options, HdrMode.HDR10, true, true))
    }

    @Test
    fun forceResetOnPauseAndRetryOriginalPositionOnlyOnce() {
        assertEquals(119_999L, change.target(120_000, 135_000))
        assertEquals(1L, change.copy(position = 0).target(0, 135_000))
        val retry = requireNotNull(change.retry(2_000))
        assertEquals(120_000L, retry.target(120_830, 135_000))
        assertEquals(HdrMode.AUTO, retry.choice)
        assertTrue(retry.rollback)
        assertNull(retry.retry(4_000))
    }
}
