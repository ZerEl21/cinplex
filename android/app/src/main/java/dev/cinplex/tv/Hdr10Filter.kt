package dev.cinplex.tv

import java.nio.ByteBuffer

// HEVC Annex B перед MediaCodec. В одном SEI рядом с HDR10+ могут находиться
// статические данные HDR10, субтитры и другие сообщения ITU-T T.35.
internal class Hdr10Filter {
    private val scan = NalSearch(64 * 1024)
    private var rbsp = ByteArray(1024)
    private var cursor = 0

    // У Media3 данные инициализации общие для всех режимов и повторных запусков.
    fun configuration(original: List<ByteArray>): List<ByteArray> = original.map { bytes ->
        val copy = ByteBuffer.wrap(bytes.copyOf())
        check(strip(copy)) { "Некорректная конфигурация HEVC" }
        copy.array().copyOf(copy.limit())
    }

    fun strip(data: ByteBuffer, removeDiscDv: Boolean = false, removePlus: Boolean = true): Boolean {
        if (data.isReadOnly || data.position() != 0 || data.limit() < 5) return false
        scan.reset()
        var start = scan.next(data, 0)
        if (start != 0) return false
        val source = data.duplicate()
        var write = 0
        while (start < data.limit()) {
            val header = start + if (data[start + 2].toInt() == 1) 3 else 4
            val payload = header + 2
            if (payload > data.limit() || data[header] < 0 || data[header + 1].toInt() and 7 == 0) return false
            val end = scan.next(data, payload)
            val type = data[header].toInt() shr 1
            if (end == payload && type !in 36..37) return false
            val kept = when {
                removeDiscDv && type in 62..63 -> 0
                removePlus && (type == 39 || type == 40) -> {
                    source.limit(end).position(payload)
                    filterSei(source)
                }
                else -> UNCHANGED
            }
            if (kept == INVALID) return false
            // Метаданные отдельного слоя или SEI только с HDR10+ пропускаем целиком.
            if (kept != 0) {
                val until = if (kept == UNCHANGED) end else payload
                if (write == start) {
                    write = until
                } else {
                    source.limit(until).position(start)
                    data.position(write)
                    data.put(source)
                    write = data.position()
                }
                if (kept > 0) write = writeEscaped(data, write, kept)
            }
            start = end
        }
        data.position(0).limit(write)
        return write != 0
    }

    // Размер сообщения не включает байты предотвращения эмуляции стартового кода.
    // Временный массив нужен только для SEI, сами видеоданные в него не попадают.
    private fun filterSei(source: ByteBuffer): Int {
        val length = source.remaining()
        if (rbsp.size < length) rbsp = ByteArray(length)
        source.get(rbsp, 0, length)
        var size = 0
        var zeros = 0
        for (i in 0 until length) {
            val b = rbsp[i].toInt()
            if (zeros == 2 && b == 3) {
                zeros = 0
                continue
            }
            rbsp[size++] = b.toByte()
            zeros = if (b == 0) zeros + 1 else 0
        }
        while (size > 0 && rbsp[size - 1].toInt() == 0) size--
        if (size == 0 || rbsp[--size] != 0x80.toByte()) return INVALID
        cursor = 0
        var kept = 0
        while (cursor < size) {
            val start = cursor
            val type = readNumber(size)
            val count = readNumber(size)
            if (type < 0 || count !in 0..(size - cursor)) return INVALID
            val plus = type == 4 && count >= HDR10_PLUS.size &&
                HDR10_PLUS.indices.all { rbsp[cursor + it] == HDR10_PLUS[it] }
            cursor += count
            if (!plus) {
                if (kept != start) rbsp.copyInto(rbsp, kept, start, cursor)
                kept += cursor - start
            }
        }
        if (kept == size) return UNCHANGED
        if (kept == 0) return 0
        rbsp[kept] = 0x80.toByte()
        return kept + 1
    }

    private fun readNumber(end: Int): Int {
        var number = 0
        while (cursor < end) {
            val b = rbsp[cursor++].toInt() and 0xff
            if (number > Int.MAX_VALUE - b) return INVALID
            number += b
            if (b != 0xff) return number
        }
        return INVALID
    }

    private fun writeEscaped(data: ByteBuffer, start: Int, size: Int): Int {
        data.position(start)
        var zeros = 0
        for (i in 0 until size) {
            val b = rbsp[i]
            if (zeros == 2 && b.toInt() in 0..3) {
                data.put(3)
                zeros = 0
            }
            data.put(b)
            zeros = if (b.toInt() == 0) zeros + 1 else 0
        }
        return data.position()
    }

    private companion object {
        const val INVALID = -2
        const val UNCHANGED = -1

        // ST 2094-40. Страна, поставщик, код поставщика и идентификатор приложения.
        val HDR10_PLUS = byteArrayOf(0xb5.toByte(), 0, 0x3c, 0, 1, 4)
    }
}
