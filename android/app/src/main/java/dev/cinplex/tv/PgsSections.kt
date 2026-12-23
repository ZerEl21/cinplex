package dev.cinplex.tv

// Секции одной графической реплики могут приходить в разных PES.
// Время показа определяет первая секция композиции, в том числе для очистки.
internal class PgsSections {
    private var bytes = ByteArray(4096)
    private var size = 0
    private var section = 0
    private var pts: Long? = null
    private var startTime = 0L

    fun reset() {
        size = 0
        section = 0
        pts = null
    }

    fun consume(data: ByteArray, offset: Int, count: Int, timeUs: Long, emit: (Long, ByteArray, Int) -> Unit) {
        var index = offset
        val end = offset + count
        while (index < end) {
            if (size == section) {
                if (data[index] == 0x16.toByte()) reset()
                startTime = timeUs
            }
            val header = section + 3
            val length = if (size < header) {
                header
            } else {
                header + (bytes[section + 1].toUByte().toInt() shl 8) + bytes[section + 2].toUByte().toInt()
            }
            if (length > 4 * 1024 * 1024) {
                reset()
                return
            }
            if (bytes.size < length) bytes = bytes.copyOf(Integer.highestOneBit(length - 1) * 2)
            val n = minOf(end - index, length - size)
            data.copyInto(bytes, size, index, index + n)
            index += n
            size += n
            if (size < length || size < header) continue
            if (size == header && (bytes[section + 1].toInt() != 0 || bytes[section + 2].toInt() != 0)) continue
            when (bytes[section].toUByte().toInt()) {
                0x16 -> pts = startTime.takeIf { it >= 0 }
                0x80 -> {
                    pts?.let { emit(it, bytes, size) }
                    reset()
                }
            }
            section = size
            if (pts == null) reset()
        }
    }
}
