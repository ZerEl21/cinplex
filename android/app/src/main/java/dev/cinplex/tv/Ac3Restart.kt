package dev.cinplex.tv

// Media3 освобождает AudioTrack асинхронно. Если открыть следующий
// AC-3 раньше, на Xiaomi его позиция иногда начинается почти с секунды.
// Даже сразу после release() выход иногда сообщает старую позицию.
// Плеер повторит вызов с тем же буфером. Видео при этом не блокируем.
internal class Ac3Restart {
    var flushedAt = 0L
        private set
    var pending = false
        private set

    fun flush(now: Long) {
        flushedAt = now
        pending = true
    }

    fun shouldWait(now: Long, releasing: Boolean): Boolean {
        val elapsed = now - flushedAt
        pending = pending && (elapsed < 100 || releasing && elapsed < 150)
        return pending
    }
}
