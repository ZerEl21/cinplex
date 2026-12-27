package dev.cinplex.tv

import androidx.annotation.OptIn
import androidx.media3.common.C
import androidx.media3.common.Format
import androidx.media3.common.MimeTypes
import androidx.media3.common.util.ParsableBitArray
import androidx.media3.common.util.ParsableByteArray
import androidx.media3.common.util.UnstableApi
import androidx.media3.extractor.Ac3Util
import androidx.media3.extractor.Extractor
import androidx.media3.extractor.ExtractorInput
import androidx.media3.extractor.ExtractorOutput
import androidx.media3.extractor.ForwardingExtractor
import androidx.media3.extractor.ForwardingExtractorOutput
import androidx.media3.extractor.PositionHolder
import androidx.media3.extractor.TrackOutput
import androidx.media3.extractor.ts.ElementaryStreamReader
import androidx.media3.extractor.ts.TsPayloadReader

// Один PID типа 0x83 может содержать два независимых звука. Регистрируем
// только встретившиеся форматы, после остальных дорожек из PMT. Так старые
// номера озвучек сохраняются, а отсутствие AC-3 не блокирует подготовку.
@OptIn(UnstableApi::class)
internal class DiscAudioTracks(ts: Extractor, private val readers: List<DiscTrueHd>) : ForwardingExtractor(ts) {
    private var pending: ExtractorOutput? = null
    private var remaining = 16_384 // По одному пакету TS за read, около 3 МиБ.

    override fun init(output: ExtractorOutput) {
        super.init(
            object : ForwardingExtractorOutput(output) {
                override fun endTracks() {
                    if (readers.isEmpty()) super.endTracks() else pending = output
                }
            }
        )
    }

    override fun read(input: ExtractorInput, seekPosition: PositionHolder): Int {
        val result = super.read(input, seekPosition)
        if (result == Extractor.RESULT_END_OF_INPUT) readers.forEach { it.endOfInputReached() }
        pending?.let { output ->
            if (result == Extractor.RESULT_END_OF_INPUT || --remaining == 0 || readers.all { it.complete }) {
                readers.forEach { it.seal() }
                pending = null
                output.endTracks()
            }
        }
        return result
    }
}

@OptIn(UnstableApi::class)
internal class DiscTrueHd(private val language: String?) : ElementaryStreamReader {
    private lateinit var output: ExtractorOutput
    private var pid = 0
    private lateinit var formatId: String
    private var sealed = false
    private var lossless: TrackOutput? = null
    private var compatible: TrackOutput? = null
    val complete get() = lossless != null && compatible != null

    // В Blu-ray один PES содержит один кадр. Размер TrueHD задан в 16-битных
    // словах 12 битами. Не выдаём частичный кадр после обрыва или перемотки.
    private val packet = ByteArray(8192)
    private var length = 0
    private var pts = C.TIME_UNSET
    private var synced = false
    private var previous = C.TIME_UNSET
    private val chunk = ByteArray(packet.size * Ac3Util.TRUEHD_RECHUNK_SAMPLE_COUNT)
    private var count = 0
    private var bytes = 0
    private var first = C.TIME_UNSET

    override fun createTracks(output: ExtractorOutput, ids: TsPayloadReader.TrackIdGenerator) {
        this.output = output
        ids.generateNewId()
        pid = ids.trackId
        formatId = ids.formatId
    }

    fun seal() {
        sealed = true
    }

    override fun seek() {
        length = 0
        pts = C.TIME_UNSET
        resetSync()
    }

    private fun resetSync() {
        synced = false
        previous = C.TIME_UNSET
        bytes = 0
        count = 0
    }

    override fun packetStarted(pesTimeUs: Long, flags: Int) {
        length = 0
        pts = pesTimeUs
    }

    override fun consume(data: ParsableByteArray) {
        val size = data.bytesLeft()
        if (size > packet.size - length) {
            length = packet.size + 1
        } else {
            data.data.copyInto(packet, length, data.position, data.position + size)
            length += size
        }
        data.skipBytes(size)
    }

    override fun packetFinished() {
        if (length !in 8..packet.size || pts == C.TIME_UNSET) return resetSync()
        if (word(0) == 0x0b77 && Ac3Util.parseAc3SyncframeSize(packet) == length) {
            ac3()
            return
        }
        if ((word(0) and 0xfff) * 2 != length) return resetSync()
        // При 48/96/192 кГц кадр длится 1/1200 с. Допускаем округление PTS в 90 кГц.
        if (synced && pts - previous !in 820L..847L) resetSync()
        if (length >= 32 && word(4) == 0xf872 && word(6) == 0x6fba) {
            val rate = (packet[8].toInt() and 0xff) ushr 4
            if (rate !in 0..2) return resetSync()
            val full = word(10) and 0x1fff
            val mask = if (full != 0) full else (word(9) ushr 7) and 31
            // Биты пар LR, LRs, LRvh, LRc, LRrs, LRsd и LRw задают по два канала.
            val channels = mask.countOneBits() + (mask and 0x679).countOneBits()
            if (channels !in 1..8) return resetSync()
            if (lossless == null) {
                if (sealed) return
                lossless = track(pid, MimeTypes.AUDIO_TRUEHD, channels, 48_000 shl rate)
            }
            synced = true
        }
        if (!synced) return
        previous = pts
        if (count == 0) first = pts
        packet.copyInto(chunk, bytes, 0, length)
        bytes += length
        // Как в Matroska, Media3 ожидает 16 кадров на блок сквозного TrueHD.
        if (++count == Ac3Util.TRUEHD_RECHUNK_SAMPLE_COUNT) flush()
    }

    private fun ac3() {
        if (compatible == null) {
            if (sealed || (packet[5].toInt() and 0xff) ushr 3 > 10) return
            val info = Ac3Util.parseAc3SyncframeInfo(ParsableBitArray(packet, length))
            if (info.mimeType != MimeTypes.AUDIO_AC3 || info.sampleRate <= 0) return
            // Вторая очередь Media3 имеет собственный ID за пределами 13 бит PID.
            // В обоих Format.id остаётся исходный PID для подписей в меню.
            compatible = track(pid + 8192, MimeTypes.AUDIO_AC3, info.channelCount, info.sampleRate)
        }
        compatible?.emit(packet, length, pts)
    }

    private fun word(at: Int) = ((packet[at].toInt() and 255) shl 8) or (packet[at + 1].toInt() and 255)

    private fun track(id: Int, mime: String, channels: Int, rate: Int) = output.track(id, C.TRACK_TYPE_AUDIO).also {
        it.format(
            Format.Builder().setId(formatId).setSampleMimeType(mime).setContainerMimeType(MimeTypes.VIDEO_MP2T)
                .setLanguage(language).setChannelCount(channels).setSampleRate(rate).build()
        )
    }

    private fun TrackOutput.emit(data: ByteArray, size: Int, timeUs: Long) {
        sampleData(ParsableByteArray(data, size), size)
        sampleMetadata(timeUs, C.BUFFER_FLAG_KEY_FRAME, size, 0, null)
    }

    private fun flush() {
        if (count != 0) lossless?.emit(chunk, bytes, first)
        count = 0
        bytes = 0
    }

    override fun endOfInputReached() = flush()
}
