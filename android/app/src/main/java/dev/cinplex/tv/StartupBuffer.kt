package dev.cinplex.tv

// Опыт на тяжёлых файлах. После первого разрешения старта решение целиком у Media3.
internal class StartupBuffer {
    private var initial = true

    fun shouldWait(positionUs: Long, bufferedUs: Long, rebuffering: Boolean, canLoad: () -> Boolean): Boolean {
        if (!initial) return false
        if (positionUs <= 0 && !rebuffering && bufferedUs < 3_000_000L && canLoad()) return true
        initial = false
        return false
    }

    companion object {
        fun applies(video: Video, positionMs: Long): Boolean =
            positionMs == 0L && (video.totalBitRate ?: 0L) >= 80_000_000L
    }
}
