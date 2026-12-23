package dev.cinplex.tv

import androidx.media3.common.C
import org.junit.Assert.assertEquals
import org.junit.Assert.assertNotEquals
import org.junit.Test

class PlaybackTracksTest {
    @Test
    fun audioAndSubtitlesSelectIndependentlyAndRestoreAfterReopening() {
        var sound = 1
        var captions = 0
        fun audio() = TrackChoice(C.TRACK_TYPE_AUDIO, sound) { sound = it }
        fun subtitles() = TrackChoice(C.TRACK_TYPE_TEXT, captions) { captions = it }
        val a = audio()
        val s = subtitles()
        assertEquals(1, a.number(2))
        assertEquals(0, s.number(2))
        a.select(2, 3)
        s.select(1, 2)
        assertEquals(2, audio().number(2))
        assertEquals(1, subtitles().number(2))
        s.select(2, 2)
        a.select(1, 3)
        assertEquals(1, audio().number(2))
        assertEquals(2, subtitles().number(2))
        s.select(0, 2)
        assertEquals(0, subtitles().number(2))
        assertEquals(1, audio().number(2))
    }

    @Test
    fun automaticFallbackAndUnavailableTracksNeverOverwriteTheChoice() {
        for (type in listOf(C.TRACK_TYPE_AUDIO, C.TRACK_TYPE_TEXT)) {
            val choice = TrackChoice(type, 2) { error("Запись без выбора") }
            assertEquals(2, choice.number(3))
            assertEquals(0, choice.number(0))
            choice.select(1, 0)
            assertEquals(1, choice.number(1))
            choice.select(2, 1)
            if (type == C.TRACK_TYPE_AUDIO) choice.select(0, 1)
            assertEquals(2, choice.number(2))
        }
    }

    @Test
    fun switchingOffAfterFallbackPersistsEvenWhenMoreSubtitlesReturn() {
        val choice = TrackChoice(C.TRACK_TYPE_TEXT, 3) { assertEquals(0, it) }
        assertEquals(1, choice.number(1))
        choice.select(0, 1)
        assertEquals(0, choice.number(4))
    }

    @Test
    fun movieCopiesSeriesSampleAndBindingsAreSeparate() {
        val movie = Video("one.mkv", "first", variantId = 7)
        val episode = movie.copy(seriesId = 7)
        assertEquals(movie.trackKey("a"), movie.copy(name = "two.mkv", uri = "new").trackKey("a"))
        assertNotEquals(movie.trackKey("a"), movie.copy(variantId = 8).trackKey("a"))
        assertNotEquals(movie.trackKey("a"), episode.trackKey("a"))
        assertNotEquals(episode.trackKey("a"), episode.copy(seriesId = 8).trackKey("a"))
        assertNotEquals(episode.trackKey("a"), episode.trackKey("b"))
        assertNotEquals(movie.trackKey("a"), movie.trackKey(null))
    }
}
