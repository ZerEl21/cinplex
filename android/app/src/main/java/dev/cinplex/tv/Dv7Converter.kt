package dev.cinplex.tv

import com.suyashbelekar.exoplayerhdrutils.libdovi.ElType
import com.suyashbelekar.exoplayerhdrutils.libdovi.LibDovi
import java.nio.ByteBuffer

internal fun interface RpuConverter {
    // Полный NAL 62 со стартовым кодом Annex B. Результат живёт до следующего кадра.
    fun convert(rpu: ByteBuffer): ByteBuffer?
}

// В ExoplayerHdrUtils 0.4.1 операция 1 вызывает libdovi convert_with_mode(2).
// Передаём JNI только RPU. Для аварийного возврата библиотека оставляет неразобранные байты как есть.
private class DoviMetadata(layer: Dv7Layer) : RpuConverter {
    private val expected = if (layer == Dv7Layer.MEL) ElType.MEL else ElType.FEL
    private val dovi = LibDovi()
    private val work = ByteBuffer.allocateDirect(MAX_RPU * 2)
    private val original = ByteBuffer.allocateDirect(MAX_RPU)
    private val scan = NalSearch(1024)

    override fun convert(rpu: ByteBuffer): ByteBuffer? {
        val size = rpu.remaining()
        if (size !in 16..MAX_RPU) return null
        original.clear()
        original.put(rpu).flip()
        work.clear()
        work.put(original)
        original.rewind()
        val written = dovi.processHevcFrame(work, size, 1, false)
        if (written != size) return null
        work.flip()
        if (work == original) return null
        // Не вызывать getFrameInfo на непроверенном RPU. В 0.4.1 при ошибке разбора
        // он повторно читает тот же NAL. Изменение выше возможно только после успешного разбора.
        val info = dovi.getFrameInfo(original, size) ?: return null
        if (info.doviProfile != 7 || info.doviElType != expected) return null
        // Обёртка дополняет укороченный RPU заполнителем NAL 38 или нулями.
        scan.reset()
        var end = scan.next(work, 4)
        while (end > 0 && work[end - 1].toInt() == 0) end--
        if (end < 12 || work[end - 1] != 0x80.toByte()) return null
        work.limit(end)
        return work
    }

    private companion object {
        const val MAX_RPU = 16 * 1024
    }
}

// MatroskaExtractor заменяет длину NAL на 00 00 00 01. Также возможен короткий префикс.
// Побайтовый доступ к прямому буферу MediaCodec дорог на Android. Читаем блоками,
// оставляя три байта перекрытия для префикса, разрезанного границей блока.
internal class NalSearch(size: Int) {
    private val bytes = ByteArray(size)
    private var offset = 0
    private var loaded = 0

    fun reset() {
        loaded = 0
    }

    fun next(data: ByteBuffer, from: Int): Int {
        val end = data.limit()
        var start = from
        while (start + 2 < end) {
            if (loaded == 0 || start + 2 >= offset + loaded) {
                offset = start
                loaded = minOf(bytes.size, end - start)
                data.position(start)
                data.get(bytes, 0, loaded)
                data.position(0)
            }
            var i = start - offset + 2
            while (i < loaded) {
                val b = bytes[i].toInt()
                if (b == 1 && bytes[i - 1].toInt() == 0 && bytes[i - 2].toInt() == 0) {
                    val long = i >= 3 && offset + i - 3 >= from && bytes[i - 3].toInt() == 0
                    return offset + i - if (long) 3 else 2
                }
                i += if (b == 0) 1 else 3
            }
            if (offset + loaded == end) break
            start = maxOf(start, offset + loaded - 3)
            loaded = 0
        }
        return end
    }
}

// Один экземпляр на видеорендерер. Только сжатый кадр перед MediaCodec, без изменения
// SampleQueue, данных инициализации кодека, временных меток и смещений исходного MKV.
internal class Dv7Converter(private val metadata: RpuConverter) {
    private val scan = NalSearch(64 * 1024)
    private var skip = IntArray(16)

    fun convert(data: ByteBuffer): Boolean {
        if (data.isReadOnly || data.position() != 0 || data.limit() < 5) return false
        scan.reset()
        var start = scan.next(data, 0)
        if (start != 0) return false
        val size = data.limit()
        var picture = false
        var count = 0
        var rpu = -1
        while (start < size) {
            val payload = start + if (data[start + 2].toInt() == 1) 3 else 4
            if (payload + 2 > size || data[payload] < 0 || data[payload + 1].toInt() and 7 == 0) return false
            val end = scan.next(data, payload + 2)
            val type = data[payload].toInt() shr 1
            if (end == payload + 2 && type !in 36..37) return false
            if (type <= 31) picture = true
            if (type == 62 || type == 63) {
                if (type == 62) {
                    if (rpu >= 0 || data[payload + 2].toInt() != 25 || data[end - 1] != 0x80.toByte()) return false
                    rpu = count
                }
                if (count == skip.size) skip = skip.copyOf(count * 2)
                skip[count++] = start
                skip[count++] = end
            }
            start = end
        }
        if (!picture) return count == 0
        if (rpu < 0 || count < 4) return false
        val input = data.duplicate()
        input.position(skip[rpu]).limit(skip[rpu + 1])
        val converted = metadata.convert(input) ?: return false
        if (converted.remaining() !in 1..(skip[rpu + 1] - skip[rpu])) return false

        // До этого места исходный кадр не менялся. Сдвигаем оставшиеся интервалы
        // только влево. В обычном случае весь большой базовый слой уже на месте.
        var read = 0
        for (i in 0 until count step 2) {
            val keep = skip[i] - read
            if (read == data.position()) {
                data.position(skip[i])
            } else if (keep > 0) {
                input.limit(skip[i]).position(read)
                data.put(input)
            }
            if (i == rpu) data.put(converted)
            read = skip[i + 1]
        }
        if (read < size) {
            input.limit(size).position(read)
            data.put(input)
        }
        data.flip()
        return true
    }

    companion object {
        fun create(layer: Dv7Layer): Dv7Converter? = try {
            Dv7Converter(DoviMetadata(layer))
        } catch (_: LinkageError) {
            null
        } catch (_: RuntimeException) {
            null
        }
    }
}
