package dev.cinplex.tv

import org.junit.Assert.assertEquals
import org.junit.Assert.assertFalse
import org.junit.Assert.assertNull
import org.junit.Assert.assertTrue
import org.junit.Test

class PlayerControlsTest {
    private val controls = PlayerControls()
    private val buttons = HudButton.entries.filter { it != HudButton.HDR }

    @Test
    fun pauseHasNoTimeoutAndResumeAllowsImmediatePause() {
        assertFalse(controls.toggle(true))
        assertTrue(controls.visible)
        assertTrue(controls.canSeek)
        assertFalse(controls.timeline)
        assertNull(controls.timeout(false))
        assertTrue(controls.toggle(false))
        assertEquals(2_000L, controls.timeout(true))
        assertFalse(controls.toggle(true))
        controls.hide()
        assertFalse(controls.visible)
        assertTrue(controls.toggle(false))
        assertEquals(2_000L, controls.timeout(true))
    }

    @Test
    fun firstVerticalPressOnlyRevealsTheHud() {
        for (dy in listOf(-1, 1)) {
            controls.move(0, dy, buttons, 0)
            assertTrue(controls.visible)
            assertNull(controls.button)
            assertFalse(controls.timeline)
            assertTrue(controls.canSeek)
            assertEquals(5_000L, controls.timeout(true))
            controls.move(0, dy, buttons, 0)
            assertEquals(dy > 0, controls.timeline)
            assertEquals(if (dy < 0) HudButton.AUDIO else null, controls.button)
            controls.hide()
        }
    }

    @Test
    fun menuKeepsPlaybackAndBackReturnsToTheSameButton() {
        controls.toggle(true)
        controls.move(0, -1, buttons, 0)
        assertEquals(HudButton.AUDIO, controls.button)
        assertFalse(controls.canSeek)
        controls.open(4)
        assertNull(controls.timeout(true))
        controls.move(0, 1, buttons, 6)
        controls.move(0, 1, buttons, 6)
        controls.move(1, 0, buttons, 6)
        assertEquals(5, controls.row)
        assertEquals(HudButton.AUDIO, controls.menu)
        controls.closeMenu()
        assertEquals(HudButton.AUDIO, controls.button)
        assertNull(controls.menu)
        assertEquals(5_000L, controls.timeout(true))
        controls.move(1, 0, buttons, 0)
        assertEquals(HudButton.INFO, controls.button)
        controls.move(0, 1, buttons, 0)
        assertTrue(controls.timeline)
        assertTrue(controls.canSeek)
        assertTrue(controls.toggle(true))
        assertFalse(controls.timeline)
    }

    @Test
    fun hdrAndSubtitlesAreReachableWithoutSeeking() {
        controls.move(0, -1, HudButton.entries, 0)
        controls.move(0, 1, HudButton.entries, 0)
        assertTrue(controls.timeline)
        controls.move(0, -1, HudButton.entries, 0)
        controls.move(1, 0, HudButton.entries, 0)
        assertEquals(HudButton.HDR, controls.button)
        controls.move(-1, 0, HudButton.entries, 0)
        controls.move(-1, 0, HudButton.entries, 0)
        controls.open(0)
        assertEquals(HudButton.SUBTITLES, controls.menu)
        assertFalse(controls.canSeek)
        controls.hide()
        assertTrue(controls.canSeek)
        assertNull(controls.menu)
    }

    @Test
    fun deltaAndTargetUseDifferentTimeValues() {
        val hint = SeekHint(1_520_000, 2_750_000, true, 123)
        assertEquals("+20:30", hint.delta)
        assertEquals("45:50", hudTime(hint.target))
        assertEquals("−0:03", SeekHint(3_000, 0, false, 124).delta)
        val longHold = hint.copy(target = hint.origin + 7_387_001, released = true)
        assertEquals("+123:07", longHold.delta)
        assertEquals(hint.pressTime, longHold.pressTime)
        assertEquals("0:00", hudTime(0))
        assertEquals("2:03:07", hudTime(7_387_001))
        assertEquals("—", hudTime(-1))
    }

    @Test
    fun trackTitleLanguageAndFormatStaySeparate() {
        val track = TrackInfo(3, "Dolby Digital", "rus", "Дубляж", 6, false, false, "5.1(side)")
        assertEquals(
            HudOption("Русский (AC-3 5.1)", "Дубляж", true, "AC-3 5.1"),
            trackDescription(track, 2, true)
        )
        assertEquals("Английский", trackLanguage("en-US"))
        assertEquals("Английский", trackLanguage("eng"))
        assertNull(trackLanguage("und"))
        assertEquals("Дорожка 2 (AC-3 5.1)", trackDescription(track.copy(language = null), 2, false).title)
        assertEquals("Main 10", hevcProfile("hvc1.2.4.L153.B0"))
        assertNull(hevcProfile("dvhe.07.06"))
        assertNull(hevcProfile(null))
    }

    @Test
    fun badgesAndTrackSelectorUseTheSameAudioLabels() {
        val stereo = TrackInfo(3, "Dolby Digital", "rus", "Дубляж", 2, false, false, "stereo")
        val audio = listOf(
            stereo,
            stereo.copy(codec = "Dolby Digital+", layout = "2.0"),
            stereo.copy(codec = "Dolby TrueHD", channels = 8, layout = "7.1", atmosConfirmed = true),
            stereo.copy(codec = "AAC", layout = "mono", channels = null)
        )
        val expected = listOf("AC-3 Стерео", "E-AC-3 Стерео", "TrueHD 7.1 Atmos", "AAC Моно")
        assertEquals(expected, Analysis(false, null, null, null, null, audio, emptyList()).badges())
        assertEquals(expected, audio.map { trackDescription(it, 1, true).format })
        assertEquals("Русский (AC-3 Стерео)", trackDescription(stereo, 1, true).title)
    }

    @Test
    fun headingUsesSeasonYearAndHandlesMissingFacts() {
        val season = PlaybackHeading("Сериал", year = 2022, season = 6, numbers = "1, 2", episode = "Встреча")
        assertEquals("Сезон 6  ·  Серия 1, 2  ·  Встреча  ·  2022  ·  56 мин", season.facts(3_360_000))
        assertEquals("2002  ·  3 ч 55 мин", PlaybackHeading("Фильм", year = 2002).facts(14_100_000))
        assertEquals("", PlaybackHeading("Файл").facts(-1))
    }
}
