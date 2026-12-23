package dev.cinplex.tv

import java.io.DataInputStream
import java.io.IOException

// Плеер адресует непрерывный TS. По сети всегда запрашиваем оригинал
// с префиксом каждого пакета, в том числе при поиске с середины пакета.
internal class M2ts(position: Long, length: Long?) {
    private val first = position % TS
    val start = packet(position)
    val size = length?.let {
        if (it <= 0 || it - 1 > Long.MAX_VALUE - position) throw IOException()
        packet(position + (it - 1)) - start + RAW
    }

    private val limit = length ?: Long.MAX_VALUE
    private var skip = first.toInt()
    private val packet = ByteArray(RAW)
    private var index = RAW

    fun available(bytes: Long): Long {
        if (bytes % RAW != 0L || bytes <= 0) throw IOException("Неполный пакет M2TS")
        return minOf(limit, bytes / RAW * TS - first)
    }

    fun read(input: DataInputStream, buffer: ByteArray, offset: Int, length: Int): Int {
        var written = 0
        while (written < length) {
            if (index == RAW) {
                input.readFully(packet)
                if (packet[4] != SYNC) throw IOException("Нарушена синхронизация M2TS")
                index = 4 + skip
                skip = 0
            }
            val n = minOf(RAW - index, length - written)
            packet.copyInto(buffer, offset + written, index, index + n)
            index += n
            written += n
        }
        return written
    }

    companion object {
        private const val RAW = 192
        private const val TS = 188
        const val PROBE_BYTES = 5 * RAW
        private const val SYNC: Byte = 0x47

        private fun packet(position: Long): Long {
            if (position < 0 || position / TS >= Long.MAX_VALUE / RAW) throw IOException()
            return position / TS * RAW
        }

        fun matches(bytes: ByteArray) = bytes.size >= PROBE_BYTES && (0..4).all { bytes[it * RAW + 4] == SYNC }
    }
}
