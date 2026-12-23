package dev.cinplex.tv

// Один экземпляр на последнее отпускание кнопки. На Xiaomi READY иногда длится
// всего 80–100 мс, затем звук останавливается даже при запасе в 50 секунд.
internal class SeekCheck(private val target: Long) {
    enum class Action { WAIT, CONFIRM, RECOVER, STALLED }

    private var readyAt: Long? = null
    private var readyPosition = 0L
    private var stalledAt: Long? = null
    private var stalledPosition = 0L
    private var retried = false
    private var wasReady = false

    // В момент сбоя часы AC-3 на Xiaomi прыгнули вперёд почти на секунду.
    // Media3 игнорирует повтор ровно в текущую миллисекунду.
    fun retryPosition(position: Long): Long = if (position == target) target + 1 else target

    fun sample(
        now: Long,
        position: Long,
        ready: Boolean,
        playing: Boolean,
        paused: Boolean,
        audioBlocked: Boolean,
        bufferedMs: Long
    ): Action {
        if (ready) wasReady = true
        if (ready && paused) return Action.CONFIRM
        if (ready && playing) {
            val since = readyAt
            val moved = position - readyPosition
            if (since == null || moved < 0 || moved > now - since + 200) {
                readyAt = now
                readyPosition = position
            } else if (moved >= 300 && now - since >= 300) {
                return Action.CONFIRM
            }
        } else {
            readyAt = null
        }
        if (!wasReady || !audioBlocked || ready || paused || bufferedMs < 3000) {
            stalledAt = null
            return Action.WAIT
        }
        if (stalledAt == null || position != stalledPosition) {
            stalledAt = now
            stalledPosition = position
            return Action.WAIT
        }
        if (now - checkNotNull(stalledAt) < 2000) return Action.WAIT
        if (retried) return Action.STALLED
        retried = true
        stalledAt = null
        return Action.RECOVER
    }
}

// Эксперимент только между запросом перехода и первым READY.
// Общая глубина чтения, начальный запуск и повторная буферизация остаются штатными.
internal class SeekBuffer(private val thresholdMs: Int) {
    @Volatile
    var pending = false

    fun canResume(bufferedUs: Long, rebuffering: Boolean, speed: Float): Boolean =
        pending && !rebuffering && speed == 1f && thresholdMs < 1000 && bufferedUs >= thresholdMs * 1000L
}
