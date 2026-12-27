package dev.cinplex.tv

import androidx.annotation.OptIn
import androidx.media3.common.C
import androidx.media3.common.Format
import androidx.media3.common.MimeTypes
import androidx.media3.common.util.ParsableByteArray
import androidx.media3.common.util.UnstableApi
import androidx.media3.extractor.DefaultExtractorInput
import androidx.media3.extractor.DiscardingTrackOutput
import androidx.media3.extractor.Extractor
import androidx.media3.extractor.ExtractorInput
import androidx.media3.extractor.ExtractorOutput
import androidx.media3.extractor.ForwardingTrackOutput
import androidx.media3.extractor.PositionHolder
import androidx.media3.extractor.SeekMap
import androidx.media3.extractor.TrackOutput
import androidx.media3.extractor.ts.TsPayloadReader
import org.junit.Assert.assertArrayEquals
import org.junit.Assert.assertEquals
import org.junit.Assert.assertTrue
import org.junit.Test

@OptIn(UnstableApi::class)
class DiscTrueHdTest {
    private val formats = mutableMapOf<Int, Format>()
    private val samples = mutableListOf<Triple<Int, Long, ByteArray>>()
    private var ended = 0
    private val output = object : ExtractorOutput {
        override fun endTracks() {
            ended++
        }
        override fun seekMap(seekMap: SeekMap) = Unit
        override fun track(id: Int, type: Int) = object : ForwardingTrackOutput(DiscardingTrackOutput()) {
            private lateinit var packet: ByteArray

            override fun format(format: Format) {
                formats[id] = format
            }

            override fun sampleData(data: ParsableByteArray, length: Int) {
                packet = data.data.copyOfRange(data.position, data.position + length)
                data.skipBytes(length)
            }

            override fun sampleMetadata(
                timeUs: Long,
                flags: Int,
                size: Int,
                offset: Int,
                cryptoData: TrackOutput.CryptoData?
            ) {
                assertEquals(size, packet.size)
                samples.add(Triple(id, timeUs, packet))
            }
        }
    }
    private val reader = DiscTrueHd(null).apply {
        createTracks(output, TsPayloadReader.TrackIdGenerator(1, 0x1100, 8192))
    }

    // Условные заголовки без декодируемого звука.
    private val sync = byteArrayOf(0, 16, 0, 0, -8, 0x72, 0x6f, -70, 0, 0x17, -128, 0x4f).copyOf(32)
    private val delta = byteArrayOf(0, 4, 0, 0, 1, 2, 3, 4)
    private val ac3 = byteArrayOf(0x0b, 0x77, 0, 0, 0, 0x40, 0x40).copyOf(128)

    private fun feed(packet: ByteArray, time: Long) {
        reader.packetStarted(time, 0)
        reader.consume(ParsableByteArray(packet.copyOfRange(0, 3)))
        reader.consume(ParsableByteArray(packet.copyOfRange(3, packet.size)))
        reader.packetFinished()
    }

    @Test
    fun preservesSeparateBytesTimestampsAndSharedPid() {
        feed(ac3, 400)
        feed(sync, 500)
        assertTrue(reader.complete)
        reader.seal()
        repeat(15) { feed(delta, 500 + (it + 1) * 833L) }
        assertEquals(2, samples.size)
        assertEquals(MimeTypes.AUDIO_AC3, formats.getValue(0x3100).sampleMimeType)
        assertEquals(MimeTypes.AUDIO_TRUEHD, formats.getValue(0x1100).sampleMimeType)
        assertEquals(8, formats.getValue(0x1100).channelCount)
        assertEquals(48_000, formats.getValue(0x1100).sampleRate)
        assertTrue(formats.values.all { streamPid(it.id) == 0x1100 })
        assertEquals(400L, samples[0].second)
        assertArrayEquals(ac3, samples[0].third)
        assertEquals(500L, samples[1].second)
        assertArrayEquals((1..15).fold(sync) { data, _ -> data + delta }, samples[1].third)
    }

    @Test
    fun waitForSyncAfterSeekTruncationOrGapAndFlushOnlyWholeFrames() {
        feed(sync, 0)
        reader.seek()
        feed(delta, 833)
        feed(sync, 1666)
        feed(delta.copyOf(7), 2499)
        feed(delta, 3332)
        feed(sync, 4165)
        feed(delta, 7000)
        feed(ByteArray(9000), 7800)
        reader.endOfInputReached()
        assertTrue(samples.isEmpty())
        feed(sync, 20000)
        feed(delta, 20833)
        reader.endOfInputReached()
        reader.endOfInputReached()
        assertEquals(20000L, samples.single().second)
        assertArrayEquals(sync + delta, samples.single().third)
    }

    @Test
    fun noLateQueuesAfterDiscoveryOrPartialAc3() {
        feed(ac3.copyOf(80), 0)
        feed(sync.copyOf(28), 100)
        assertTrue(formats.isEmpty())
        feed(sync, 1000)
        reader.seal()
        feed(ac3, 1500)
        reader.endOfInputReached()
        assertEquals(setOf(0x1100), formats.keys)
        assertEquals(0x1100, samples.single().first)
    }

    @Test
    fun incompletePairDoesNotHoldUpTheRestOfTheMovie() {
        val source = object : Extractor {
            override fun init(output: ExtractorOutput) = output.endTracks()
            override fun sniff(input: ExtractorInput) = true
            override fun read(input: ExtractorInput, seekPosition: PositionHolder) = Extractor.RESULT_CONTINUE
            override fun seek(position: Long, timeUs: Long) = Unit
            override fun release() = Unit
        }
        val extractor = DiscAudioTracks(source, listOf(reader))
        val input = DefaultExtractorInput(ByteArray(0).inputStream()::read, 0, C.LENGTH_UNSET.toLong())
        val holder = PositionHolder()
        extractor.init(output)
        feed(ac3, 0)
        extractor.read(input, holder)
        assertEquals(0, ended)
        repeat(17_000) { extractor.read(input, holder) }
        assertEquals(1, ended)
        feed(sync, 500)
        assertEquals(setOf(0x3100), formats.keys)
    }
}
