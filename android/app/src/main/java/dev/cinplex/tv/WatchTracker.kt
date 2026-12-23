package dev.cinplex.tv

import java.io.Serializable

internal data class WatchCheckpoint(
    val sessionId: String,
    val sequence: Long,
    val duration: Long,
    val readyOnce: Boolean,
    val advanced: Boolean
) : Serializable

// Принимает подтверждённое время плеера. Цель удержания кнопки и объём
// загруженного буфера сюда не попадают.
internal class WatchTracker(
    private val session: WatchSession,
    restored: WatchCheckpoint? = null,
    private val submit: (WatchUpdate) -> Unit
) {
    var position = session.positionMs
        private set
    private var duration = restored?.duration ?: 0L
    private var sequence = restored?.sequence ?: 0L
    private var savedAt = position
    private var seeking = false
    private var readyOnce = restored?.readyOnce ?: false
    private var advanced = restored?.advanced ?: false
    private var closed = false

    fun checkpoint() = WatchCheckpoint(session.id, sequence, duration, readyOnce, advanced)

    fun seek() {
        seeking = true
        advanced = false
    }

    fun sample(ms: Long, length: Long, ready: Boolean, playing: Boolean) {
        if (closed || !ready || ms < 0) return
        readyOnce = true
        if (length > 0) duration = length
        if (!seeking && playing && ms > position) advanced = true
        position = ms
        if (seeking) {
            seeking = false
            savedAt = position
            save()
        } else if (playing && ms - savedAt >= 10_000) {
            save()
        }
    }

    fun save() {
        if (!closed && !seeking && position >= 30_000) publish("save")
    }

    fun background() {
        // Перемотка старого плеера уже не завершится. После pause точка
        // обычно отправлена слушателем, при остановке не дублируем её.
        seeking = false
        if (savedAt != position) save()
    }

    fun finish(ended: Boolean, failed: Boolean) {
        if (closed) return
        closed = true
        publish(
            when {
                failed || seeking -> "stop"
                ended -> "ended"
                advanced -> "exit"
                else -> "stop"
            }
        )
    }

    private fun publish(event: String) {
        savedAt = position
        // Если запуск оборвался до готовности, закрываем сеанс без новой даты просмотра.
        val point = if (readyOnce) position else 0L
        val length = if (duration >= point) duration else 0L
        submit(WatchUpdate(session.variant, session.id, ++sequence, point, length, event))
    }
}
