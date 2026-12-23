package dev.cinplex.tv

import androidx.media3.common.MimeTypes
import org.junit.Assert.assertEquals
import org.junit.Assert.assertFalse
import org.junit.Assert.assertTrue
import org.junit.Test

class AudioOutputTest {
    @Test
    fun decodingIsTheDefaultAndOnlyExplicitChoiceEnablesPassthrough() {
        assertEquals(AudioMode.DECODE, AudioMode.stored(null))
        assertEquals(AudioMode.DECODE, AudioMode.stored("unknown"))
        for (mode in AudioMode.entries) assertEquals(mode, AudioMode.stored(mode.name))
    }

    @Test
    fun decodingBlocksEncodedOutputEvenWhenSystemAdvertisesIt() {
        for (mime in listOf(
            MimeTypes.AUDIO_DTS_HD,
            MimeTypes.AUDIO_DTS,
            MimeTypes.AUDIO_AC3,
            MimeTypes.AUDIO_E_AC3,
            MimeTypes.AUDIO_TRUEHD,
            MimeTypes.AUDIO_AAC
        )) {
            assertFalse(mime, AudioMode.DECODE.allowsOutput(mime))
            assertTrue(mime, AudioMode.PASSTHROUGH.allowsOutput(mime))
        }
        assertFalse(AudioMode.DECODE.allowsOutput(null))
    }

    @Test
    fun bothModesAllowPcmAndReportActualOutput() {
        for (mode in AudioMode.entries) assertTrue(mode.allowsOutput(MimeTypes.AUDIO_RAW))
        val decoded = audioStatus(AudioMode.DECODE, null, 2, 48000)
        val fallback = audioStatus(AudioMode.PASSTHROUGH, null, 2, 48000)
        val direct = audioStatus(AudioMode.PASSTHROUGH, "DTS-HD", 7, 48000)
        assertTrue(decoded.contains("PCM, 2"))
        assertTrue(fallback.contains("PCM вместо сквозного"))
        assertTrue(direct.contains("DTS-HD, 7"))
        assertFalse(direct.contains("PCM"))
    }
}
