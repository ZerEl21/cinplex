package dev.cinplex.tv

import androidx.media3.common.MimeTypes

// Media3 освобождает AudioTrack асинхронно. Если открыть следующий
// AC-3 раньше, на Xiaomi его позиция иногда начинается почти с секунды.
// Даже сразу после release() выход иногда сообщает старую позицию.
// Плеер повторит вызов с тем же буфером. Видео при этом не блокируем.
internal class Ac3Restart {
    private var ac3 = false
    var flushedAt = 0L
        private set
    var pending = false
        private set

    // В сквозном режиме Media3 всё равно может декодировать дорожку в PCM.
    // При смене формата не переносим ожидание на другой аудиовыход.
    fun configure(outputMimeType: String?) {
        ac3 = outputMimeType == MimeTypes.AUDIO_AC3
        if (!ac3) pending = false
    }

    fun flush(now: Long) {
        if (!ac3) return
        flushedAt = now
        pending = true
    }

    fun shouldWait(now: Long, releasing: Boolean): Boolean {
        val elapsed = now - flushedAt
        pending = pending && (elapsed < 100 || releasing && elapsed < 150)
        return pending
    }
}
