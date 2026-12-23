package dev.cinplex.tv

internal class DtsFrames {
    private var timeUs = 0L
    private var pending = 0

    fun reset() {
        pending = 0
    }

    fun push(pts: Long, size: Int, extension: Boolean, emit: (timeUs: Long, bytes: Int, trailing: Int) -> Unit) {
        // После поиска первой может прийти лишь вторая половина кадра.
        // Если передать её в AudioTrack, на весь сеанс получится неверная длительность.
        if (extension && pending == 0) return
        if (extension && pts == timeUs) {
            emit(pts, pending + size, 0)
            reset()
        } else {
            if (pending != 0) emit(timeUs, pending, size)
            timeUs = pts
            pending = if (extension) 0 else size
        }
    }
}
