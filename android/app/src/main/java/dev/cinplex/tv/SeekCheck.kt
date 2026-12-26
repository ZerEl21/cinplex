package dev.cinplex.tv

// Один экземпляр на последнее отпускание кнопки. На Xiaomi READY иногда длится
// всего 80–100 мс, затем звук останавливается даже при запасе в 50 секунд.
internal class SeekCheck(val target: Long, val retried: Boolean = false) {
    enum class Action { WAIT, CONFIRM, RECOVER, STALLED }

    private var readyAt: Long? = null
    private var readyPosition = 0L
    private var stalledAt: Long? = null
    private var stalledPosition = 0L
    private var previousPosition = 0L
    private var stalledReady = false
    private var wasReady = retried
    var stoppedMs = 0L
        private set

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
        bufferedMs: Long,
        watchReady: Boolean = false
    ): Action {
        stoppedMs = 0
        if (ready) wasReady = true
        if (ready && paused) return Action.CONFIRM
        if (ready && playing) {
            val since = readyAt
            val moved = position - readyPosition
            if (since == null || moved < 0 || moved > now - since + 200) {
                readyAt = now
                readyPosition = position
            } else if (position > previousPosition && moved >= 300 && now - since >= 300) {
                return Action.CONFIRM
            }
            previousPosition = position
        } else {
            readyAt = null
        }
        // После быстрого перехода внутри буфера оба рендерера могут остаться
        // готовы. Одного скачка часов недостаточно для подтверждения движения.
        val watching = if (ready) playing && watchReady else wasReady && audioBlocked
        if (!watching || paused || bufferedMs < 3000) {
            stalledAt = null
            return Action.WAIT
        }
        if (stalledAt == null || position != stalledPosition || ready != stalledReady) {
            stalledAt = now
            stalledPosition = position
            stalledReady = ready
            return Action.WAIT
        }
        stoppedMs = now - checkNotNull(stalledAt)
        if (stoppedMs < 2000) return Action.WAIT
        // Лимит расходуем только при фактической отправке seekTo вне колбэков.
        return if (retried) Action.STALLED else Action.RECOVER
    }

    fun retry() = SeekCheck(target, retried = true)
}

// Эксперимент только между запросом перехода и первым READY.
// Общая глубина чтения, начальный запуск и повторная буферизация остаются штатными.
internal class SeekBuffer(private val thresholdMs: Int) {
    @Volatile
    var pending = false

    fun canResume(bufferedUs: Long, rebuffering: Boolean, speed: Float): Boolean =
        pending && !rebuffering && speed == 1f && thresholdMs < 1000 && bufferedUs >= thresholdMs * 1000L
}
