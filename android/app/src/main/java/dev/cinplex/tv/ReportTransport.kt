package dev.cinplex.tv

import java.io.IOException
import java.util.concurrent.TimeUnit
import javax.net.ssl.HttpsURLConnection

private const val API = "/api/v1/diagnostics"
private const val PROBE_BYTES = 64L * 1024 * 1024

private fun HttpsURLConnection.success(status: Int) {
    if (responseCode == 401) throw AccessDenied()
    if (responseCode != status) throw IOException()
}

internal fun HomeTransport.command(action: String) {
    require(action in listOf("start", "stop", "discard"))
    request("$API/$action", "POST") { success(204) }
}

internal fun HomeTransport.sendReport(full: Boolean) {
    // Оценка сдвига часов по кратчайшему обмену. Сами задержки считаются
    // по монотонным часам каждого устройства.
    val (rtt, offset) = List(3) {
        val before = System.currentTimeMillis()
        val remote = request("$API/clock", "POST") {
            success(200)
            inputStream.bufferedReader().use { it.readLine()?.toLongOrNull() } ?: throw IOException()
        }
        val elapsed = System.currentTimeMillis() - before
        elapsed to remote - before - elapsed / 2
    }.minBy { it.first }
    journal.event("sync", "rttMs" to rtt)
    val bytes = journal.snapshot(full)
    val mode = if (full) "full" else "recent"
    request("$API/send/$mode", "POST") {
        doOutput = true
        setFixedLengthStreamingMode(bytes.size)
        setRequestProperty("Content-Type", "application/x-ndjson")
        setRequestProperty("X-Cinplex-Offset", offset.toString())
        outputStream.use { it.write(bytes) }
        success(204)
    }
}

internal enum class Probe(val title: String) {
    NETWORK("Сеть без диска"),
    DISK("Чтение файла на ПК"),
    FILE("Передача файла на ТВ")
}

internal fun HomeTransport.probe(probe: Probe): Long {
    val video = if (probe == Probe.NETWORK) {
        null
    } else {
        val api = ClientApi(this)
        val details = api.variant(journal.lastVariant ?: throw IOException()).details
        api.prepare(details).also { if (it.montage != null) throw IOException() }
    }
    val start = System.nanoTime()
    fun read(input: java.io.InputStream, expected: Long): Pair<Long, Long> {
        val data = ByteArray(64 * 1024)
        var count = 0L
        while (count < expected) {
            if (System.nanoTime() - start > 30_000_000_000L) throw IOException()
            val size = input.read(data, 0, minOf(data.size.toLong(), expected - count).toInt())
            if (size <= 0) throw IOException()
            count += size
        }
        return count to TimeUnit.NANOSECONDS.toMillis(System.nanoTime() - start).coerceAtLeast(1)
    }
    val (count, ms) = when (probe) {
        Probe.NETWORK -> request("$API/network", "POST") {
            success(200)
            if (contentLengthLong != PROBE_BYTES) throw IOException()
            inputStream.use { read(it, PROBE_BYTES) }
        }
        Probe.DISK -> request("$API/read/${video!!.variantId}", "POST") {
            readTimeout = 32_000
            setRequestProperty("X-Cinplex-Version", video.uri.substringAfterLast('/'))
            success(200)
            val fields = inputStream.bufferedReader().use { it.readLine() }?.split(" ") ?: throw IOException()
            val size = fields.getOrNull(0)?.toLongOrNull() ?: throw IOException()
            val time = fields.getOrNull(1)?.toLongOrNull() ?: throw IOException()
            if (size !in 1..PROBE_BYTES || time < 1) throw IOException()
            size to time
        }
        Probe.FILE -> open(video!!, 0, PROBE_BYTES).use { read(it.input, it.length) }
    }
    val speed = count * 8 / ms / 1000
    journal.event("probe", "type" to probe.name, "speedMbps" to speed, "bytes" to count, "elapsedMs" to ms)
    return speed
}
