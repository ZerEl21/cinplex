package dev.cinplex.tv

import android.net.Uri
import androidx.annotation.OptIn
import androidx.media3.common.C
import androidx.media3.common.Format
import androidx.media3.common.MimeTypes
import androidx.media3.common.util.ParsableByteArray
import androidx.media3.common.util.TimestampAdjuster
import androidx.media3.common.util.UnstableApi
import androidx.media3.extractor.DtsUtil
import androidx.media3.extractor.Extractor
import androidx.media3.extractor.ExtractorOutput
import androidx.media3.extractor.ExtractorsFactory
import androidx.media3.extractor.ForwardingExtractorOutput
import androidx.media3.extractor.ForwardingTrackOutput
import androidx.media3.extractor.TrackOutput
import androidx.media3.extractor.text.DefaultSubtitleParserFactory
import androidx.media3.extractor.ts.DefaultTsPayloadReaderFactory
import androidx.media3.extractor.ts.ElementaryStreamReader
import androidx.media3.extractor.ts.PesReader
import androidx.media3.extractor.ts.TsExtractor
import androidx.media3.extractor.ts.TsPayloadReader

// В таблице потоков Blu-ray код 0x86 обозначает DTS-HD MA.
// Обычный TS-демультиплексор трактует его как сообщения SCTE-35.
@OptIn(UnstableApi::class)
internal class DiscStreams(
    private val plan: DiscDvPlan?,
    private val journal: ReportJournal? = null,
    private val loadIndex: (Boolean) -> ClipIndex? = { null }
) : ExtractorsFactory {
    override fun createExtractors() = extractors(false)

    override fun createExtractors(uri: Uri, responseHeaders: Map<String, List<String>>) =
        extractors(responseHeaders[ClipIndex.HEADER]?.singleOrNull() == ClipIndex.VERSION)

    internal fun extractors(indexed: Boolean): Array<Extractor> {
        val dv = plan?.takeUnless { it.bypass }?.let(::DiscDvTrack)
        val clock = TimestampAdjuster(0)
        val readers = DiscReaders(dv)
        val ts = TsExtractor(
            TsExtractor.MODE_SINGLE_PMT,
            0,
            DefaultSubtitleParserFactory(),
            clock,
            readers,
            // На UHD между соседними PCR измерено до 1 223 880 байт TS.
            // Стандартное окно в 112 800 байт пропускает даже ближайшую метку.
            2 * 1024 * 1024
        )
        val streams = DiscAudioTracks(ts, readers.trueHd)
        val index = if (indexed) loadIndex(dv != null) else null
        return arrayOf(if (index == null) streams else IndexedTs(streams, clock, index, journal))
    }
}

@OptIn(UnstableApi::class)
private class DiscReaders(private val dv: DiscDvTrack?) : TsPayloadReader.Factory {
    val trueHd = mutableListOf<DiscTrueHd>()

    private val standard = DefaultTsPayloadReaderFactory(
        DefaultTsPayloadReaderFactory.FLAG_ENABLE_HDMV_DTS_AUDIO_STREAMS or
            DefaultTsPayloadReaderFactory.FLAG_IGNORE_SPLICE_INFO_STREAM
    )

    override fun createInitialPayloadReaders() = standard.createInitialPayloadReaders()

    override fun createPayloadReader(streamType: Int, esInfo: TsPayloadReader.EsInfo): TsPayloadReader? =
        when (streamType) {
            TsExtractor.TS_STREAM_TYPE_H265 -> if (dv != null) {
                PesReader(dv.Reader())
            } else {
                standard.createPayloadReader(streamType, esInfo)
            }
            0x83 -> PesReader(DiscTrueHd(esInfo.language).also { trueHd.add(it) })
            0x85, 0x86 -> standard.createPayloadReader(TsExtractor.TS_STREAM_TYPE_DTS_HD, esInfo)?.let(::DtsHd)
            0x90 -> PesReader(PgsReader(esInfo.language))
            0x80 -> null // LPCM у Blu-ray. Обычный TS может принять за видео MPEG-2.
            else -> standard.createPayloadReader(streamType, esInfo)
        }
}

// В M2TS ядро DTS и расширение HD приходят отдельными PES с одинаковым
// временем. Оба уже записаны в очередь Media3. Подтверждаем их как один
// аудиокадр, иначе AudioTrack дважды учитывает его длительность.
@OptIn(UnstableApi::class)
private class DtsHd(private val reader: TsPayloadReader) : TsPayloadReader by reader {
    private val frames = DtsFrames()
    private var frameType = DtsUtil.FRAME_TYPE_UNKNOWN

    override fun init(
        timestampAdjuster: TimestampAdjuster,
        extractorOutput: ExtractorOutput,
        idGenerator: TsPayloadReader.TrackIdGenerator
    ) {
        val output = object : ForwardingExtractorOutput(extractorOutput) {
            override fun track(id: Int, type: Int) = object : ForwardingTrackOutput(super.track(id, type)) {
                override fun sampleData(data: ParsableByteArray, length: Int) {
                    if (frameType == DtsUtil.FRAME_TYPE_UNKNOWN && length >= 4) {
                        val position = data.position
                        frameType = DtsUtil.getFrameType(data.readInt())
                        data.position = position
                    }
                    super.sampleData(data, length)
                }

                override fun sampleMetadata(
                    timeUs: Long,
                    flags: Int,
                    size: Int,
                    offset: Int,
                    cryptoData: TrackOutput.CryptoData?
                ) {
                    val extension = frameType == DtsUtil.FRAME_TYPE_EXTENSION_SUBSTREAM
                    frames.push(timeUs, size, extension) { time, bytes, trailing ->
                        super.sampleMetadata(time, flags, bytes, trailing + offset, cryptoData)
                    }
                    frameType = DtsUtil.FRAME_TYPE_UNKNOWN
                }
            }
        }
        reader.init(timestampAdjuster, output, idGenerator)
    }

    override fun seek() {
        frames.reset()
        frameType = DtsUtil.FRAME_TYPE_UNKNOWN
        reader.seek()
    }
}

@OptIn(UnstableApi::class)
private class PgsReader(private val language: String?) : ElementaryStreamReader {
    private lateinit var track: TrackOutput
    private val sections = PgsSections()
    private var timeUs = C.TIME_UNSET

    override fun createTracks(output: ExtractorOutput, ids: TsPayloadReader.TrackIdGenerator) {
        ids.generateNewId()
        track = output.track(ids.trackId, C.TRACK_TYPE_TEXT)
        track.format(
            Format.Builder().setId(ids.formatId).setSampleMimeType(MimeTypes.APPLICATION_PGS)
                .setLanguage(language).build()
        )
    }

    override fun seek() {
        sections.reset()
        timeUs = C.TIME_UNSET
    }

    override fun packetStarted(pesTimeUs: Long, flags: Int) {
        timeUs = pesTimeUs
    }

    override fun consume(data: ParsableByteArray) {
        val count = data.bytesLeft()
        sections.consume(data.data, data.position, count, timeUs) { pts, bytes, size ->
            track.sampleData(ParsableByteArray(bytes, size), size)
            track.sampleMetadata(pts, C.BUFFER_FLAG_KEY_FRAME, size, 0, null)
        }
        data.skipBytes(count)
    }
}
