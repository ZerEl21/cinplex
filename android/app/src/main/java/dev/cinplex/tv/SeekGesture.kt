package dev.cinplex.tv

/** Удержание не зависит от частоты повторов кнопки. Переход один при отпускании. */
internal class SeekGesture {
    private var direction = 0
    var origin = 0L
        private set
    private var largeSteps = false
    private var started = 0L
    private var end = 0L
    private var last = 0L

    fun press(sign: Int, now: Long, position: Long, duration: Long, timeline: Boolean = false): Long? {
        if (duration <= 0) return null
        if (direction != sign) {
            direction = sign
            largeSteps = timeline
            origin = position
            started = now
            last = now
            end = duration
        }
        return preview(now)
    }

    fun preview(now: Long): Long? {
        if (direction == 0) return null
        last = maxOf(last, now)
        val held = last - started
        val seconds = when {
            largeSteps -> 300 * (1 + held / 750)
            held < 500 -> 10
            held < 1500 -> 10 + (held - 500) / 200 * 10
            else -> 60 + (held - 1500) / 300 * 60
        }
        return (origin + direction * seconds * 1000).coerceIn(0, end)
    }

    fun release(sign: Int, now: Long): Long? {
        if (direction != sign) return null
        val target = preview(now)
        cancel()
        return target
    }

    fun cancel() {
        direction = 0
    }
}
