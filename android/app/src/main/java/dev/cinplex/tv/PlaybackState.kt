package dev.cinplex.tv

import androidx.compose.runtime.Composable
import androidx.compose.runtime.getValue
import androidx.compose.runtime.mutableStateOf
import androidx.compose.runtime.saveable.Saver
import androidx.compose.runtime.saveable.rememberSaveable
import androidx.compose.runtime.setValue
import androidx.lifecycle.Lifecycle
import androidx.lifecycle.compose.LifecycleEventEffect
import java.io.Serializable

// В задаче Android храним только точку возврата. После выгрузки процесса
// получаем адрес и состав фильма заново, без POST /start и смены сеанса на других ТВ.
internal data class PlaybackBookmark(
    val variant: Long,
    val version: String?,
    val position: Long,
    val watch: WatchCheckpoint?
) : Serializable

internal class PlaybackState(private val sync: WatchSync?, restored: PlaybackBookmark? = null) {
    var pending by mutableStateOf(restored)
        private set
    var video by mutableStateOf<Video?>(null)
        private set
    val open get() = video != null || pending != null
    var tracker: WatchTracker? = null
        private set
    var position = 0L
    private var autoPlay = false

    // Разрешение на автоматический старт действует от ОК до первого плеера.
    // «Домой» отменяет его в том числе во время сетевого запроса.
    fun request() {
        autoPlay = true
    }

    fun background() {
        autoPlay = false
    }

    fun takeAutoPlay() = autoPlay.also { autoPlay = false }

    fun start(file: Video) {
        val saved = pending
        position = saved?.position ?: file.session?.positionMs ?: 0L
        tracker = file.session?.let { session ->
            WatchTracker(session, saved?.watch) { requireNotNull(sync).enqueue(it) }
        }
        video = file
        pending = null
    }

    fun restore(file: Video): Boolean {
        val saved = pending ?: return false
        if (file.variantId != saved.variant || file.savedVersion != saved.version) return false
        val session = saved.watch?.let { WatchSession(saved.variant, it.sessionId, saved.position) }
        start(file.copy(session = session))
        return true
    }

    fun snapshot(): PlaybackBookmark? {
        val file = video ?: return pending
        val variant = file.variantId ?: return null
        return PlaybackBookmark(variant, file.savedVersion, position, tracker?.checkpoint())
    }

    fun close() {
        video = null
        pending = null
        tracker = null
        autoPlay = false
    }
}

// Для составного фильма сервер заново собирает и проверяет плейлист этого варианта.
private val Video.savedVersion get() = if (montage == null) version else null

@Composable
internal fun rememberPlayback(sync: WatchSync?): PlaybackState {
    val state = rememberSaveable(
        saver = Saver(save = { it.snapshot() }, restore = { PlaybackState(sync, it) })
    ) { PlaybackState(sync) }
    LifecycleEventEffect(Lifecycle.Event.ON_PAUSE) { state.background() }
    return state
}
