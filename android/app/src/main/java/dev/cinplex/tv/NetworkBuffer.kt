package dev.cinplex.tv

import android.content.Context
import androidx.core.content.edit
import java.io.IOException
import java.io.InputStream
import java.io.InterruptedIOException

private const val MIB = 1024 * 1024

internal enum class ReadBlock(val kib: Int) {
    K128(128),
    K256(256),
    K512(512),
    M1(1024);

    val bytes get() = kib * 1024
    val title get() = if (kib == 1024) "1 МиБ" else "$kib КиБ"

    fun stream(input: InputStream, journal: ReportJournal? = null) = BlockInput(input, this, journal)
}

// Один экземпляр на диапазон. HTTPS может вернуть всего несколько КиБ даже
// при запросе 1 МиБ. Первый ответ отдаём сразу, затем собираем блоки.
internal class BlockInput(
    private val source: InputStream,
    block: ReadBlock,
    private val journal: ReportJournal? = null
) : InputStream() {
    private val data = ByteArray(block.bytes)
    private var cursor = 0
    private var end = 0
    private var failure: IOException? = null
    var blocks = 0L
        private set
    var reads = 0L
        private set

    private fun ready(): Boolean {
        if (cursor < end) return true
        failure?.let { throw it }
        cursor = 0
        end = 0
        val start = System.nanoTime()
        try {
            do {
                if (Thread.currentThread().isInterrupted) throw InterruptedIOException()
                val count = source.read(data, end, data.size - end)
                if (count < 0) break
                if (count == 0) throw IOException("Пустое чтение")
                reads++
                journal?.received?.addAndGet(count.toLong())
                journal?.reads?.incrementAndGet()
                end += count
                // На медленной сети не ждём следующих порций ради полного блока.
            } while (blocks > 0 && end < data.size && System.nanoTime() - start < 200_000_000L)
        } catch (error: IOException) {
            // На границе дозагрузки не теряем уже полученную часть блока.
            if (end == 0 || Thread.currentThread().isInterrupted) throw error
            failure = error
        }
        if (end == 0) return false
        blocks++
        journal?.blocks?.incrementAndGet()
        return true
    }

    override fun read(): Int = if (ready()) data[cursor++].toInt() and 255 else -1

    override fun read(buffer: ByteArray, offset: Int, length: Int): Int {
        if (offset < 0 || length < 0 || offset > buffer.size - length) throw IndexOutOfBoundsException()
        if (length == 0) return 0
        if (!ready()) return -1
        val count = minOf(length, end - cursor)
        data.copyInto(buffer, offset, cursor, cursor + count)
        cursor += count
        return count
    }

    override fun close() = source.close()
}

internal data class NetworkBuffer(val targetMiB: Int, val block: ReadBlock) {
    val targetBytes get() = targetMiB * MIB

    fun save(context: Context) {
        preferences(context).edit {
            putInt("bufferMiB", targetMiB)
            putInt("blockKiB", block.kib)
        }
    }

    companion object {
        val heapMiB get() = (Runtime.getRuntime().maxMemory() / MIB).toInt()

        // Резерв для остального приложения, включая чтение и декодирование.
        // На малой куче ограничиваем даже исходные 128 МиБ.
        fun limitMiB(heapMiB: Int): Int = when {
            heapMiB >= 256 + 64 -> 256
            heapMiB >= 128 + 64 -> 128
            else -> (heapMiB / 2).coerceAtLeast(1)
        }

        fun stored(bufferMiB: Int, blockKiB: Int, heapMiB: Int): NetworkBuffer {
            val requested = if (bufferMiB == 256) 256 else 128
            val block = ReadBlock.entries.firstOrNull { it.kib == blockKiB } ?: ReadBlock.K128
            return NetworkBuffer(minOf(requested, limitMiB(heapMiB)), block)
        }

        fun read(context: Context) = with(preferences(context)) {
            stored(getInt("bufferMiB", 128), getInt("blockKiB", 128), heapMiB)
        }

        private fun preferences(context: Context) = context.getSharedPreferences("network-buffer", Context.MODE_PRIVATE)
    }
}
