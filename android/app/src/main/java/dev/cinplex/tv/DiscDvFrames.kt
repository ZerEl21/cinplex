package dev.cinplex.tv

import java.io.IOException
import java.nio.ByteBuffer

// Отдельный тип для повторного открытия исходного M2TS без сборки DV.
// Ошибки сети, диска и звуковых дорожек не должны приводить к смене изображения.
internal class DiscDvException(reason: String) : IOException(reason)

internal class DiscDvPlan(val level: Int, val fps: Double) {
    // Откат относится ко всему запуску фильма, включая следующие вхождения MPLS.
    @Volatile
    var bypass = false
        private set

    fun fallback(): Boolean {
        if (bypass) return false
        bypass = true
        return true
    }
}

internal fun Video.discDvPlan(): DiscDvPlan? {
    val info = analysis ?: return null
    if ((!transportStream && montage == null) || info.container != "M2TS" || !info.dvSeparate ||
        info.width != 3840 || info.height != 2160 || info.interlaced ||
        info.copy(dvSeparate = false).confirmedDv7 == null
    ) {
        return null
    }
    val fps = info.fps ?: return null
    val level = when {
        fps !in 23.0..60.0 -> return null
        fps <= 24 -> 6
        fps <= 30 -> 7
        fps <= 48 -> 8
        else -> 9
    }
    return DiscDvPlan(level, fps)
}

private const val MAX_FRAME = 4 * 1024 * 1024
private const val MAX_QUEUED = 8 * 1024 * 1024
private const val MAX_PAIRS = 12
private val prefix = byteArrayOf(0, 0, 0, 1)
private val elPrefix = byteArrayOf(0, 0, 1, 0x7e, 1)

internal class DiscBytes {
    var data = ByteArray(1024)
        private set
    var size = 0
        private set

    fun clear() {
        size = 0
    }

    fun append(source: ByteArray, offset: Int = 0, count: Int = source.size) {
        if (count > MAX_FRAME - size) throw DiscDvException("frameSize")
        if (size + count > data.size) data = data.copyOf(maxOf(size + count, data.size * 2).coerceAtMost(MAX_FRAME))
        source.copyInto(data, size, offset, offset + count)
        size += count
    }
}

// На UHD Blu-ray ожидаем один выровненный кадр (AU) в PES. Проверяем это по
// first_slice_segment_in_pic_flag, а не по числу NAL или пакетов TS.
internal class DiscFrame {
    var bytes = DiscBytes()
    var timeUs = 0L
    var key = false
    var endOfPicture = 0
    var sps = -1
    var spsEnd = -1
    var vps = -1
    var ppsEnd = -1

    fun parse(scan: NalSearch, extra: DiscBytes?) {
        val data = bytes.data
        val input = ByteBuffer.wrap(data, 0, bytes.size)
        scan.reset()
        var start = scan.next(input, 0)
        if (start != 0) throw DiscDvException("annexB")
        vps = -1
        sps = -1
        ppsEnd = -1
        endOfPicture = bytes.size
        var picture = false
        var rpu = -1
        var rpuEnd = 0
        extra?.clear()
        while (start < bytes.size) {
            val pos = start + if (data[start + 2].toInt() == 1) 3 else 4
            if (pos + 2 > bytes.size || data[pos] < 0 || data[pos + 1].toInt() and 7 == 0) {
                throw DiscDvException("nalHeader")
            }
            val type = data[pos].toInt() shr 1
            val end = scan.next(input, pos + 2)
            // У EOS и EOB может быть только двухбайтный заголовок.
            if (pos + 2 == end && type !in 36..37) throw DiscDvException("emptyNal")
            when (type) {
                in 0..31 -> {
                    val first = data[pos + 2] < 0
                    if (first == picture || endOfPicture != bytes.size) throw DiscDvException("slice")
                    if (first) key = type in 16..21
                    picture = true
                }
                32 -> vps = start
                33 -> {
                    sps = pos
                    spsEnd = end
                }
                34 -> ppsEnd = end
                36, 37 -> endOfPicture = minOf(endOfPicture, start)
                62 -> {
                    if (extra == null || rpu >= 0 || data[pos + 2].toInt() != 25) throw DiscDvException("rpu")
                    rpu = pos
                    rpuEnd = end
                    while (rpuEnd > pos && data[rpuEnd - 1].toInt() == 0) rpuEnd--
                    if (rpuEnd - pos !in 12..16380 || data[rpuEnd - 1] != 0x80.toByte()) {
                        throw DiscDvException("rpuEnd")
                    }
                }
                63 -> throw DiscDvException("alreadyMerged")
            }
            // Оставляем один AUD и один конец последовательности от BL.
            if (extra != null && type !in 35..37 && type != 62) {
                extra.append(elPrefix)
                extra.append(data, pos, end - pos)
            }
            start = end
        }
        if (!picture) throw DiscDvException("noPicture")
        if (extra != null) {
            if (rpu < 0) throw DiscDvException("missingRpu")
            extra.append(prefix)
            extra.append(data, rpu, rpuEnd - rpu)
        }
    }

    fun hasHeaders() = vps >= 0 && sps > vps && spsEnd < ppsEnd && ppsEnd <= endOfPicture
}

// Два PesReader используют общий TimestampAdjuster, поэтому одинаковый PTS
// даёт одинаковое время даже при отсутствии DTS. Порядок всегда задаёт BL.
// До первой парной точки входа после seek допустим хвост предыдущей группы.
internal class DiscDvFrames(private val emit: (DiscFrame, DiscBytes) -> Unit) {
    private val scan = NalSearch(32 * 1024)
    private var extra = DiscBytes()
    private val base = ArrayDeque<DiscFrame>()
    private val layer = ArrayDeque<DiscFrame>()
    private var queued = 0
    private var synced = false
    private var seekingFrames = 0
    private var ended = 0
    val bl = Input(false)
    val el = Input(true)

    fun reset() {
        bl.clear()
        el.clear()
        base.clear()
        layer.clear()
        queued = 0
        synced = false
        seekingFrames = 0
        ended = 0
    }

    inner class Input(private val enhancement: Boolean) {
        private var current = DiscFrame()
        private var spare: DiscFrame? = null
        private var reading = false

        fun clear() {
            reading = false
            current.bytes.clear()
        }

        fun start(timeUs: Long) {
            current.bytes.clear()
            current.timeUs = timeUs
            reading = true
        }

        fun consume(bytes: ByteArray, offset: Int, count: Int) {
            if (reading) current.bytes.append(bytes, offset, count)
        }

        fun finish() {
            if (!reading) return
            reading = false
            val frame = current
            frame.parse(scan, if (enhancement) extra else null)
            val queue = if (enhancement) layer else base
            if (enhancement) {
                val raw = frame.bytes
                frame.bytes = extra
                extra = raw
            }
            if (queue.size >= MAX_PAIRS || queued + frame.bytes.size > MAX_QUEUED) {
                if (synced) throw DiscDvException("queueLimit")
                // Хвост без парного начала после перемотки может длиться целую GOP.
                while (queue.isNotEmpty()) recycle(queue.removeFirst())
            }
            if (!synced) {
                if (++seekingFrames > 300) throw DiscDvException("noKeyPair")
                if (queue.isEmpty() && (!frame.key || !frame.hasHeaders())) return
            }
            queued += frame.bytes.size
            queue.addLast(frame)
            // Освободить текущий буфер до вызова emit. При обычном чередовании
            // нужны только два постоянных буфера на вход.
            current = spare ?: DiscFrame()
            spare = null
            drain()
        }

        fun recycle(frame: DiscFrame) {
            queued -= frame.bytes.size
            spare = frame
        }

        fun end() {
            if (++ended == 2 && (!synced || base.isNotEmpty() || layer.isNotEmpty())) {
                throw DiscDvException("unpairedEnd")
            }
        }
    }

    private fun drain() {
        while (base.isNotEmpty() && layer.isNotEmpty()) {
            val b = base.first()
            val e = layer.first()
            if (!synced) {
                // Поиск по PCR может попасть между BL и EL одного кадра. До первой
                // пары сравниваем только точки входа, у B-кадров PTS не монотонен.
                if (!b.key || !b.hasHeaders() || (e.key && e.hasHeaders() && b.timeUs < e.timeUs)) {
                    bl.recycle(base.removeFirst())
                    continue
                }
                if (!e.key || !e.hasHeaders() || e.timeUs < b.timeUs) {
                    el.recycle(layer.removeFirst())
                    continue
                }
            }
            if (b.timeUs != e.timeUs || b.key != e.key) throw DiscDvException("pairMismatch")
            if (b.bytes.size + e.bytes.size > MAX_FRAME) throw DiscDvException("mergedSize")
            emit(b, e.bytes)
            synced = true
            bl.recycle(base.removeFirst())
            el.recycle(layer.removeFirst())
        }
    }
}
