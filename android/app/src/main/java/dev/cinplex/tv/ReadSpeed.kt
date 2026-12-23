package dev.cinplex.tv

import java.util.concurrent.atomic.AtomicLong

// Один счётчик на просмотр, включая новые диапазоны. Пишет поток чтения,
// интервалы закрывает плеер. Паузы между чтениями входят в среднюю скорость.
internal class ReadSpeed(private var sinceMs: Long) {
    private val bytes = AtomicLong()
    private var lastMbps: Long? = null

    fun received(count: Int) {
        bytes.addAndGet(count.toLong())
    }

    fun sample(nowMs: Long): Long? {
        val elapsed = nowMs - sinceMs
        if (elapsed >= 5000) {
            val bits = bytes.getAndSet(0) * 8
            lastMbps = bits / (elapsed * 1000)
            sinceMs = nowMs
        }
        return lastMbps
    }
}
