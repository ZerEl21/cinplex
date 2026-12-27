package dev.cinplex.tv

import androidx.annotation.OptIn
import androidx.media3.common.C
import androidx.media3.common.util.TimestampAdjuster
import androidx.media3.common.util.UnstableApi
import androidx.media3.extractor.DefaultExtractorInput
import androidx.media3.extractor.DiscardingTrackOutput
import androidx.media3.extractor.Extractor
import androidx.media3.extractor.ExtractorInput
import androidx.media3.extractor.ExtractorOutput
import androidx.media3.extractor.PositionHolder
import androidx.media3.extractor.SeekMap
import androidx.media3.extractor.SeekPoint
import java.nio.ByteBuffer
import org.junit.Assert.assertEquals
import org.junit.Test

@OptIn(UnstableApi::class)
class IndexedTsTest {
    private val clock = TimestampAdjuster(0)
    private val index = checkNotNull(
        ClipIndex.decode(
            ByteBuffer.allocate(32).put("CPI1".toByteArray()).putInt(200).putInt(0).putInt(450_000)
                .putInt(1).putInt(0).putInt(44_800).putInt(100).array(),
            false
        )
    )
    private lateinit var map: SeekMap
    private val calls = mutableListOf<Pair<Long, Long>>()

    private val original = object : SeekMap {
        override fun isSeekable() = true
        override fun getDurationUs() = 10_000_000L
        override fun getSeekPoints(timeUs: Long) = SeekMap.SeekPoints(SeekPoint(timeUs, 333))
    }

    private val ts = object : Extractor {
        lateinit var sink: ExtractorOutput
        override fun sniff(input: ExtractorInput) = true
        override fun release() = Unit
        override fun seek(position: Long, timeUs: Long) {
            calls.add(position to timeUs)
        }

        override fun init(output: ExtractorOutput) {
            sink = output
        }

        override fun read(input: ExtractorInput, seekPosition: PositionHolder): Int {
            if (input.position == 0L) {
                sink.track(0x1011, C.TRACK_TYPE_VIDEO)
                sink.seekMap(original)
            }
            assertEquals(input.position, input.peekPosition)
            return Extractor.RESULT_CONTINUE
        }
    }

    @Test
    fun keepsPresentationTimeAndFallsBackOnPacketMismatch() {
        val extractor = IndexedTs(ts, clock, index, null)
        extractor.init(
            object : ExtractorOutput {
                override fun track(id: Int, type: Int) = DiscardingTrackOutput()
                override fun endTracks() = Unit
                override fun seekMap(seekMap: SeekMap) {
                    map = seekMap
                }
            }
        )
        fun feed(position: Long, packet: ByteArray) {
            val input = DefaultExtractorInput(packet.inputStream()::read, position, index.tsLength)
            extractor.read(input, PositionHolder())
        }
        val target = 1_500_000L
        val pos = 100L * 188
        feed(0, byteArrayOf())
        assertEquals(333L, map.getSeekPoints(target).first.position)
        clock.adjustSampleTimestamp(100_000)
        assertEquals(SeekPoint(target, pos), map.getSeekPoints(target).first)
        extractor.seek(pos, target)
        // PTS 90 000. Проверяем, что предпросмотр пакета не сдвигает поток.
        val packet = byteArrayOf(
            0x47, 0x50, 0x11, 0x10, 0, 0, 1, -32, 0, 0, -128, -128, 5, 0x21, 0, 5, -65, 0x21
        ).copyOf(188)
        feed(pos, packet)
        assertEquals(listOf(pos to 0L), calls)
        extractor.seek(pos, target)
        feed(pos, ByteArray(188))
        assertEquals(listOf(pos to 0L, pos to 0L, pos to target), calls)
        assertEquals(333L, map.getSeekPoints(target).first.position)
        extractor.seek(333L, target)
        assertEquals(333L to target, calls.last())
    }
}
