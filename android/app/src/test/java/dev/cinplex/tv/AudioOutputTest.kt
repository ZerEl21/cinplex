package dev.cinplex.tv

import android.media.AudioFormat
import androidx.media3.common.C
import androidx.media3.common.MimeTypes
import androidx.media3.common.audio.AudioMixingUtil
import androidx.media3.common.audio.AudioProcessor
import java.nio.ByteBuffer
import java.nio.ByteOrder
import org.junit.Assert.assertEquals
import org.junit.Assert.assertFalse
import org.junit.Assert.assertTrue
import org.junit.Test

class AudioOutputTest {
    @Test
    fun onlyExistingXiaomiInstallationsInheritTheOldStereoLimit() {
        assertEquals(DecodeChannels.AUTO, DecodeChannels.initial(firstRun = true, xiaomi = true))
        assertEquals(DecodeChannels.AUTO, DecodeChannels.initial(firstRun = true, xiaomi = false))
        assertEquals(DecodeChannels.AUTO, DecodeChannels.initial(firstRun = false, xiaomi = false))
        assertEquals(DecodeChannels.STEREO, DecodeChannels.initial(firstRun = false, xiaomi = true))
    }

    @Test
    fun channelsDefaultToAutoAndSurviveSwitchingOutput() {
        val automatic = AudioSettings(AudioMode.DECODE, DecodeChannels.AUTO)
        assertEquals(automatic, AudioSettings.stored(null, null))
        assertEquals(automatic, AudioSettings.stored("DECODE", "unknown"))
        assertFalse(automatic.stereo)
        val stereo = AudioSettings.stored("DECODE", "STEREO")
        assertTrue(stereo.stereo)
        val direct = AudioSettings.stored("PASSTHROUGH", stereo.channels.name)
        assertFalse(direct.stereo)
        assertEquals(stereo, direct.copy(mode = AudioMode.DECODE))
        assertEquals("Сквозной вывод", direct.title)
        assertEquals("Декодирование · Стерео 2.0", stereo.title)
    }

    @Test
    fun stereoLeavesMonoAndStereoUnchanged() {
        assertTrue(stereoMatrix(1, AudioFormat.CHANNEL_OUT_MONO).isIdentity)
        assertTrue(stereoMatrix(2, AudioFormat.CHANNEL_OUT_STEREO).isIdentity)
    }

    @Test
    fun centerOnlyPcmProducesEqualNonSilentSamplesOnBothSides() {
        val input = AudioProcessor.AudioFormat(48000, 6, C.ENCODING_PCM_16BIT)
        val output = AudioProcessor.AudioFormat(48000, 2, C.ENCODING_PCM_16BIT)
        val frame = ByteBuffer.allocate(input.bytesPerFrame).order(ByteOrder.nativeOrder())
        frame.putShort(4, 12000)
        val result = ByteBuffer.allocate(output.bytesPerFrame).order(ByteOrder.nativeOrder())
        val matrix = stereoMatrix(6, AudioFormat.CHANNEL_OUT_5POINT1)
        AudioMixingUtil.mix(frame, input, result, output, matrix, 1, false, true)
        assertTrue(result.getShort(0) > 0)
        assertEquals(result.getShort(0), result.getShort(2))
    }

    @Test
    fun surroundKeepsSpeechOnBothSidesAndSeparatesLeftAndRightWithoutClipping() {
        for (mask in listOf(
            AudioFormat.CHANNEL_OUT_5POINT1,
            AudioFormat.CHANNEL_OUT_6POINT1,
            AudioFormat.CHANNEL_OUT_7POINT1_SURROUND
        )) {
            val count = mask.countOneBits()
            val matrix = stereoMatrix(count, mask)
            assertEquals(2, matrix.outputChannelCount)
            fun left(input: Int) = matrix.getMixingCoefficient(input, 0)
            fun right(input: Int) = matrix.getMixingCoefficient(input, 1)
            assertTrue(left(2) > 0f)
            assertEquals(left(2), right(2))
            for (i in listOf(0, 4)) {
                assertTrue(left(i) > 0f)
                assertEquals(0f, right(i))
                assertEquals(0f, left(i + 1))
                assertEquals(left(i), right(i + 1))
            }
            if (count == 7) assertTrue(left(6) > 0f && right(6) == left(6))
            if (count == 8) assertTrue(left(6) > 0f && right(7) == left(6))
            for (output in 0..1) {
                val sum = (0 until count).sumOf { matrix.getMixingCoefficient(it, output).toDouble() }
                assertEquals(1.0, sum, 0.00001)
            }
        }
    }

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
