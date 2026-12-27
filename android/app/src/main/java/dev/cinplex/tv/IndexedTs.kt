package dev.cinplex.tv

import androidx.annotation.OptIn
import androidx.media3.common.C
import androidx.media3.common.util.TimestampAdjuster
import androidx.media3.common.util.UnstableApi
import androidx.media3.extractor.Extractor
import androidx.media3.extractor.ExtractorInput
import androidx.media3.extractor.ExtractorOutput
import androidx.media3.extractor.ForwardingExtractor
import androidx.media3.extractor.ForwardingExtractorOutput
import androidx.media3.extractor.PositionHolder
import androidx.media3.extractor.SeekMap
import androidx.media3.extractor.SeekPoint

@OptIn(UnstableApi::class)
internal class IndexedTs(
    ts: Extractor,
    private val clock: TimestampAdjuster,
    private val index: ClipIndex,
    private val journal: ReportJournal?
) : ForwardingExtractor(ts) {
    private var video = false
    private var length = C.LENGTH_UNSET.toLong()
    private var pending: ClipIndex.Point? = null
    private var targetUs = 0L

    // getSeekPoints вызывается на потоке плеера, seek и read на потоке загрузки.
    @Volatile
    private var enabled = false

    override fun init(output: ExtractorOutput) {
        super.init(
            object : ForwardingExtractorOutput(output) {
                override fun track(id: Int, type: Int) = super.track(id, type).also {
                    if (type == C.TRACK_TYPE_VIDEO && id == 0x1011) video = true
                }

                override fun seekMap(seekMap: SeekMap) {
                    enabled = video && length == index.tsLength && seekMap.isSeekable &&
                        index.supports(seekMap.durationUs)
                    super.seekMap(
                        object : SeekMap by seekMap {
                            override fun getSeekPoints(timeUs: Long): SeekMap.SeekPoints {
                                val point = entry(timeUs) ?: return seekMap.getSeekPoints(timeUs)
                                // Меняется только адрес чтения. Точное время показа выбирает Media3.
                                return SeekMap.SeekPoints(SeekPoint(timeUs, point.position))
                            }
                        }
                    )
                }
            }
        )
    }

    private fun entry(timeUs: Long): ClipIndex.Point? {
        if (!enabled || clock.firstSampleTimestampUs != 0L) return null
        return index.point(timeUs, clock.timestampOffsetUs)
    }

    override fun seek(position: Long, timeUs: Long) {
        pending = null
        val point = entry(timeUs)
        if (timeUs == 0L || point == null || point.position != position) {
            if (timeUs > 0) fallback(timeUs)
            super.seek(position, timeUs)
            return
        }
        // Ненулевое время запускает в TsExtractor ещё один поиск по PCR.
        // Ноль сбрасывает накопленные PES, сохраняя известный сдвиг часов.
        super.seek(position, 0)
        targetUs = timeUs
        if (position > 0) pending = point
    }

    override fun read(input: ExtractorInput, seekPosition: PositionHolder): Int {
        length = input.length
        val point = pending
        if (point != null) {
            val packet = ByteArray(188)
            val valid = input.position == point.position && input.peekFully(packet, 0, packet.size, true) &&
                point.matches(packet)
            input.resetPeekPosition()
            pending = null
            if (valid) {
                journal?.event(
                    "decoder",
                    "type" to "clpiSeek",
                    "targetMs" to targetUs / 1000,
                    "offset" to point.position
                )
            } else {
                fallback(targetUs)
                super.seek(input.position, targetUs)
            }
        }
        return super.read(input, seekPosition)
    }

    private fun fallback(timeUs: Long) {
        // Пока TsExtractor ищет PCR, новая команда может отменить чтение.
        // Не смешиваем этот незавершённый поиск с прямыми переходами.
        enabled = false
        journal?.event("decoder", "type" to "pcrSeek", "targetMs" to timeUs / 1000)
    }
}
