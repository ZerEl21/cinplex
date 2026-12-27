package dev.cinplex.tv

import androidx.annotation.OptIn
import androidx.media3.common.C
import androidx.media3.common.ColorInfo
import androidx.media3.common.Format
import androidx.media3.common.MimeTypes
import androidx.media3.common.util.ParsableByteArray
import androidx.media3.common.util.UnstableApi
import androidx.media3.container.NalUnitUtil
import androidx.media3.extractor.ExtractorOutput
import androidx.media3.extractor.TrackOutput
import androidx.media3.extractor.ts.ElementaryStreamReader
import androidx.media3.extractor.ts.TsPayloadReader

// Один экземпляр на TsExtractor. В MODE_SINGLE_PMT первый trackId совпадает с PID.
// В Media3 регистрируем только основное видео. Оба PES остаются у штатного
// PesReader, включая общий пересчёт времени, сброс и завершение последнего PES.
@OptIn(UnstableApi::class)
internal class DiscDvTrack(private val plan: DiscDvPlan) {
    private val frames = DiscDvFrames(::emit)
    private lateinit var track: TrackOutput
    private lateinit var formatId: String
    private var configured = false
    private val chunk = ParsableByteArray()

    inner class Reader : ElementaryStreamReader {
        private lateinit var input: DiscDvFrames.Input

        override fun createTracks(output: ExtractorOutput, ids: TsPayloadReader.TrackIdGenerator) {
            ids.generateNewId()
            input = when (ids.trackId) {
                0x1011 -> {
                    track = output.track(ids.trackId, C.TRACK_TYPE_VIDEO)
                    formatId = ids.formatId
                    frames.bl
                }
                0x1015 -> frames.el
                else -> throw DiscDvException("unexpectedPid")
            }
        }

        override fun seek() = frames.reset()

        override fun packetStarted(pesTimeUs: Long, flags: Int) {
            if (pesTimeUs == C.TIME_UNSET) throw DiscDvException("missingPts")
            input.start(pesTimeUs)
        }

        override fun consume(data: ParsableByteArray) {
            val count = data.bytesLeft()
            input.consume(data.data, data.position, count)
            data.skipBytes(count)
        }

        override fun packetFinished() = input.finish()

        override fun endOfInputReached() = input.end()
    }

    private fun emit(bl: DiscFrame, extra: DiscBytes) {
        if (!configured) {
            track.format(format(bl))
            configured = true
        }
        // Передаём участки одного сэмпла без промежуточной копии всего 4K-кадра.
        write(bl.bytes, 0, bl.endOfPicture)
        write(extra, 0, extra.size)
        write(bl.bytes, bl.endOfPicture, bl.bytes.size)
        val flags = if (bl.key) C.BUFFER_FLAG_KEY_FRAME else 0
        track.sampleMetadata(bl.timeUs, flags, bl.bytes.size + extra.size, 0, null)
    }

    private fun write(bytes: DiscBytes, start: Int, end: Int) {
        if (start == end) return
        chunk.reset(bytes.data, end)
        chunk.position = start
        track.sampleData(chunk, end - start)
    }

    private fun format(bl: DiscFrame): Format {
        val sps = try {
            NalUnitUtil.parseH265SpsNalUnit(bl.bytes.data, bl.sps, bl.spsEnd, null)
        } catch (_: RuntimeException) {
            throw DiscDvException("invalidSps")
        }
        if (sps.width != 3840 || sps.height != 2160 || sps.bitDepthLumaMinus8 != 2 ||
            sps.bitDepthChromaMinus8 != 2 || sps.colorTransfer != C.COLOR_TRANSFER_ST2084 ||
            sps.colorSpace != C.COLOR_SPACE_BT2020 || sps.colorRange != C.COLOR_RANGE_LIMITED
        ) {
            throw DiscDvException("unexpectedSps")
        }
        val color = ColorInfo.Builder().setColorSpace(sps.colorSpace).setColorRange(sps.colorRange)
            .setColorTransfer(sps.colorTransfer).setLumaBitdepth(10).setChromaBitdepth(10).build()
        return Format.Builder().setId(formatId).setContainerMimeType(MimeTypes.VIDEO_MP2T)
            .setSampleMimeType(MimeTypes.VIDEO_DOLBY_VISION).setCodecs("dvhe.07.0${plan.level}")
            .setWidth(sps.width).setHeight(sps.height).setPixelWidthHeightRatio(sps.pixelWidthHeightRatio)
            .setColorInfo(color).setFrameRate(plan.fps.toFloat()).setMaxNumReorderSamples(sps.maxNumReorderPics)
            .setInitializationData(listOf(bl.bytes.data.copyOfRange(bl.vps, bl.ppsEnd))).build()
    }
}
