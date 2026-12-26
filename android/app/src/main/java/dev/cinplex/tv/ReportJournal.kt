package dev.cinplex.tv

import com.google.gson.JsonObject
import com.google.gson.JsonParser
import java.io.File
import java.io.IOException
import java.util.concurrent.TimeUnit
import java.util.concurrent.atomic.AtomicLong
import kotlin.random.Random

// Только технические поля. Без URI, названий, ключей, исключений и содержимого Logcat.
internal class ReportJournal(
    private val now: () -> Long = System::currentTimeMillis,
    private val elapsed: () -> Long = { TimeUnit.NANOSECONDS.toMillis(System.nanoTime()) }
) {
    private val gate = Any()
    private val disk = Any()
    private val requests = AtomicLong(Random.nextLong(1, Long.MAX_VALUE / 2))
    private val recent = ArrayDeque<Pair<Long, String>>()
    private val pending = ArrayList<String>()
    private var file: File? = null
    private var length = 0
    private var records = 0
    private var since: Long? = null
    private var latestVideo: String? = null
    private val dvContext = ArrayDeque<String>()
    var lastVariant: Long? = null
    val received = AtomicLong()
    val consumed = AtomicLong()
    val reads = AtomicLong()
    val blocks = AtomicLong()

    @Volatile
    var saved = false
        private set

    @Volatile
    var failed = false
        private set

    val recording get() = synchronized(gate) { since != null }

    fun request() = requests.incrementAndGet()

    fun attach(target: File) = synchronized(disk) {
        file = target
        if (target.exists() && now() - target.lastModified() > TimeUnit.DAYS.toMillis(7)) target.delete()
        saved = target.isFile && target.length() > 0
    }

    private fun trim(time: Long) {
        while (recent.isNotEmpty() && (recent.size > 2000 || time - recent.first().first > 300_000)) {
            recent.removeFirst()
        }
    }

    fun event(kind: String, vararg fields: Pair<String, Any?>) {
        val row = JsonObject()
        row.addProperty("ms", now())
        row.addProperty("kind", kind)
        for ((key, value) in fields) {
            when (value) {
                is Boolean -> row.addProperty(key, if (value) 1 else 0)
                is Number -> row.addProperty(key, value.toLong())
                is String -> row.addProperty(key, value.take(80).replace(unsafe, "_").replace(address, "_"))
            }
        }
        val line = row.toString()
        synchronized(gate) {
            val time = elapsed()
            recent.addLast(time to line)
            if (kind == "video") {
                latestVideo = line
                dvContext.clear()
            }
            if (kind == "decoder" && row["type"]?.asString?.startsWith("dv") == true) {
                if (row["type"].asString == "dvTrack") dvContext.clear()
                if (dvContext.size >= 128) dvContext.removeFirst()
                dvContext.addLast(line)
            }
            trim(time)
            val start = since ?: return
            if (time - start >= 1_800_000 || length + line.length + 1 > LIMIT || records >= 12_000) {
                since = null
                return
            }
            pending.add(line)
            records++
            length += line.length + 1
        }
    }

    // Диск только из Dispatchers.IO. Видеопоток не ждёт записи.
    fun start() = synchronized(disk) {
        val target = file ?: throw IOException()
        target.writeText("")
        synchronized(gate) {
            length = 0
            records = 0
            failed = false
            since = elapsed()
            pending.clear()
            event("start")
        }
        flush()
    }

    fun flush(stop: Boolean = false) = synchronized(disk) {
        val batch = synchronized(gate) {
            val start = since
            if (start != null && (stop || elapsed() - start >= 1_800_000)) {
                event("stop")
                since = null
            }
            trim(elapsed())
            pending.joinToString("") { it + "\n" }.also { pending.clear() }
        }
        if (batch.isNotEmpty()) {
            try {
                (file ?: throw IOException()).appendText(batch)
                saved = true
            } catch (e: IOException) {
                synchronized(gate) { since = null }
                failed = true
                throw e
            }
        }
    }

    fun discard() = synchronized(disk) {
        synchronized(gate) {
            since = null
            pending.clear()
        }
        file?.let { if (it.exists() && !it.delete()) throw IOException() }
        saved = false
        failed = false
    }

    fun snapshot(full: Boolean): ByteArray = synchronized(disk) {
        if (full) {
            flush(true)
            val target = file ?: throw IOException()
            if (target.length() !in 1..LIMIT.toLong()) throw IOException()
            val data = target.readBytes()
            // После аварийного выхода последняя запись могла быть неполной.
            return@synchronized data.copyOf(data.lastIndexOf(10.toByte()) + 1)
        }
        val lines = synchronized(gate) {
            trim(elapsed())
            val copy = recent.map { it.second }
            val video = latestVideo
            if (video == null || !copy.any { it.contains("\"kind\":\"sample\"") }) return@synchronized copy
            buildList {
                if (video !in copy) add(video)
                addAll(copy)
                // Снимок на момент отправки. Сохраняем исходное время отдельно,
                // чтобы не сдвигать начало хронологии на старом сервере.
                val timestamp = now()
                for (line in dvContext) {
                    if (line in copy) continue
                    val row = JsonParser.parseString(line).asJsonObject
                    row.addProperty("timeMs", row["ms"].asLong)
                    row.addProperty("ms", timestamp)
                    add(row.toString())
                }
            }
        }
        lines.joinToString("\n").toByteArray()
    }

    companion object {
        private const val LIMIT = 1_900_000
        private val unsafe = Regex("[^A-Za-z0-9 _.,()+-]")
        private val address = Regex("""\d+\.\d+\.\d+\.\d+""")
    }
}
