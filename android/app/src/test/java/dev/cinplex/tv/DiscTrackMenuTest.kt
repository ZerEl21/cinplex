package dev.cinplex.tv

import androidx.annotation.OptIn
import androidx.media3.common.C
import androidx.media3.common.Format
import androidx.media3.common.MimeTypes
import androidx.media3.common.util.UnstableApi
import org.junit.Assert.assertEquals
import org.junit.Assert.assertNull
import org.junit.Test

@OptIn(UnstableApi::class)
class DiscTrackMenuTest {
    private fun track(pid: Int, mime: String, selected: Boolean = false, supported: Boolean = true): PlayerTrack {
        val format = Format.Builder().setId("1/$pid").setSampleMimeType(mime).build()
        return PlayerTrack(format, selected, supported)
    }

    @Test
    fun usesPidAndCodecWithoutMovingSelectionOrAddingUnavailableTracks() {
        val core = TrackInfo(3, "Dolby Digital", "eng", null, 6, false, false, "5.1", 448000, pid = 0x1100)
        val hd = core.copy(
            index = 2,
            codec = "Dolby TrueHD",
            channels = 8,
            layout = "7.1",
            bitRate = null,
            firstFrameBitRate = 7200000,
            atmosConfirmed = true
        )
        val other = core.copy(index = 4, language = "rus", pid = 0x1101, bitRate = 640000)
        val tracks = listOf(
            track(0x1100, MimeTypes.AUDIO_TRUEHD, supported = false),
            track(0x1101, MimeTypes.AUDIO_AC3, selected = true),
            track(0x1100, MimeTypes.AUDIO_AC3),
            track(0x1102, MimeTypes.AUDIO_AC3)
        )
        val result = tracks.menu(C.TRACK_TYPE_AUDIO, listOf(hd, core, other), true)
        assertEquals(3, result.options.size)
        assertEquals(HudOption("Русский (AC-3 5.1)", "PID 1101  ·  640 кбит/с", true, "AC-3 5.1"), result.selected)
        assertEquals("Английский (AC-3 5.1)", result.options[1].title)
        assertEquals("PID 1100  ·  448 кбит/с", result.options[1].caption)
        assertEquals("Дорожка 3 (AC-3)", result.options[2].title)
        assertEquals("PID 1100  ·  7200 кбит/с (первый кадр)", trackDescription(hd, 1, false).caption)
    }

    @Test
    fun reversedPgsTracksAndOldServer() {
        val pgs = TrackInfo(7, "PGS", "rus", null, null, false, false, pid = 0x12a1)
        val groups = listOf(track(0x12a0, MimeTypes.APPLICATION_PGS), track(0x12a1, MimeTypes.APPLICATION_PGS))
        val menu = groups.menu(C.TRACK_TYPE_TEXT, listOf(pgs, pgs.copy(pid = 0x12a0, language = "eng")), true)
        assertEquals("Выключены", menu.selected?.title)
        assertEquals("Английский (PGS)", menu.options[1].title)
        assertEquals("Русский (PGS)", menu.options[2].title)
        assertEquals("PID 12A1", menu.options[2].caption)
        assertEquals("PID 12A0", groups.menu(C.TRACK_TYPE_TEXT, null, true).options[1].caption)
        assertNull(groups.menu(C.TRACK_TYPE_TEXT, null, false).options[1].caption)
        assertNull(streamPid("1/8191"))
        assertNull(streamPid("1/unknown"))
    }
}
