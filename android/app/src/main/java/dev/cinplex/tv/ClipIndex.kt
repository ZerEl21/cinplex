package dev.cinplex.tv

import java.nio.ByteBuffer
import kotlin.math.abs

// Время в таблице абсолютное, в плеере отсчитывается от первого DTS или PTS.
// Для каждого клипа используем его собственный сдвиг TimestampAdjuster.
internal class ClipIndex private constructor(
    val tsLength: Long,
    private val start45: Long,
    private val end45: Long,
    private val times: LongArray,
    private val packets: LongArray,
    private val enhancementFirst: BooleanArray,
    private val count: Int
) {
    class Point(val time45: Long, val packet: Long, val pid: Int) {
        val position = packet * 188

        // До передачи в TsExtractor сверяем пакет по месту. Одного совпадения
        // длины недостаточно, если рядом с клипом остался чужой CLPI.
        fun matches(ts: ByteArray): Boolean {
            fun byte(i: Int) = ts[i].toInt() and 255
            if (ts.size != 188 || byte(0) != 0x47 || (byte(1) and 0xdf) != (0x40 or (pid shr 8)) ||
                byte(2) != (pid and 255) || (byte(3) and 0xd0) != 0x10
            ) {
                return false
            }
            val pes = if (byte(3) and 32 != 0) 5 + byte(4) else 4
            if (pes + 14 > ts.size || byte(pes) != 0 || byte(pes + 1) != 0 || byte(pes + 2) != 1 ||
                byte(pes + 7) and 128 == 0 || byte(pes + 8) < 5
            ) {
                return false
            }
            val p = pes + 9
            val pts = ((byte(p).toLong() and 14) shl 29) or (byte(p + 1).toLong() shl 22) or
                ((byte(p + 2).toLong() and 254) shl 14) or (byte(p + 3).toLong() shl 7) or
                (byte(p + 4).toLong() shr 1)
            return pts shr 9 == time45 shr 8
        }
    }

    private val durationUs = (end45 - start45) * 1000 / 45

    fun supports(mediaDurationUs: Long) = mediaDurationUs > 0 && abs(mediaDurationUs - durationUs) <= TOLERANCE_US

    fun point(timeUs: Long, offsetUs: Long): Point? {
        val originUs = -start45 * 1000 / 45
        if (timeUs !in 1..durationUs + TOLERANCE_US ||
            offsetUs !in (originUs - TOLERANCE_US)..(originUs + TOLERANCE_US)
        ) {
            return null
        }
        val target45 = (timeUs - offsetUs) * 45 / 1000
        // CLPI отбросил младшие 9 бит PTS. Даже конец интервала точки
        // должен предшествовать цели, иначе можно пропустить нужный кадр.
        val last = target45 - 256
        var low = 0
        var high = count
        while (low < high) {
            val middle = (low + high) ushr 1
            if (times[middle] <= last) low = middle + 1 else high = middle
        }
        if (low == 0) return if (timeUs <= TOLERANCE_US) Point(0, 0, 0) else null
        val i = low - 1
        if (target45 - times[i] > 5 * 45_000) return null
        return Point(times[i], packets[i], if (enhancementFirst[i]) 0x1015 else 0x1011)
    }

    companion object {
        const val HEADER = "X-Cinplex-Index"
        const val VERSION = "CPI1"
        const val MAX_BYTES = 24 + 2 * 65_536 * 8
        private const val TOLERANCE_US = 2_000_000L

        fun decode(bytes: ByteArray, paired: Boolean): ClipIndex? {
            if (bytes.size !in 24..MAX_BYTES) return null
            val data = ByteBuffer.wrap(bytes)
            fun unsigned() = data.int.toLong() and 0xffffffffL
            if (data.int != 0x43504931) return null // CPI1
            val packets = unsigned()
            val start = unsigned()
            val end = unsigned()
            val bl = data.int
            val el = data.int
            if (start >= end || bl !in 1..65_536 || el !in 0..65_536 || data.remaining() != (bl + el) * 8) {
                return null
            }
            val times = LongArray(bl)
            val positions = LongArray(bl)
            val enhancementFirst = BooleanArray(bl)
            var count = 0
            var cursor = 0
            for (layer in 0..1) {
                var previous = -1L
                var lastPacket = -1L
                repeat(if (layer == 0) bl else el) { i ->
                    val time = unsigned()
                    val packet = unsigned()
                    if (time and 255 != 0L || time + 255 < start || time >= end || time <= previous ||
                        packet <= lastPacket || packet >= packets
                    ) {
                        return null
                    }
                    previous = time
                    lastPacket = packet
                    if (layer == 0) {
                        times[i] = time
                        positions[i] = packet
                    } else if (paired) {
                        // Сопоставляем по PTS, а не по порядковому номеру.
                        while (cursor < bl && times[cursor] < time) cursor++
                        if (cursor < bl && times[cursor] == time) {
                            if (packet == positions[cursor]) return null
                            times[count] = time
                            enhancementFirst[count] = packet < positions[cursor]
                            positions[count] = minOf(packet, positions[cursor])
                            count++
                            cursor++
                        }
                    }
                }
            }
            if (!paired) count = bl
            if (count == 0) return null
            return ClipIndex(packets * 188, start, end, times, positions, enhancementFirst, count)
        }
    }
}
