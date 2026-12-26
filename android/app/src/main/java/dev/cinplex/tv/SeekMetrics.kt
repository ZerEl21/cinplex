package dev.cinplex.tv

import android.os.Handler
import android.os.SystemClock
import android.util.Log
import androidx.annotation.OptIn
import androidx.compose.runtime.getValue
import androidx.compose.runtime.mutableLongStateOf
import androidx.compose.runtime.mutableStateOf
import androidx.compose.runtime.setValue
import androidx.media3.common.C
import androidx.media3.common.PlaybackException
import androidx.media3.common.Player
import androidx.media3.common.util.UnstableApi
import androidx.media3.exoplayer.ExoPlayer
import androidx.media3.exoplayer.analytics.AnalyticsListener
import androidx.media3.exoplayer.analytics.PlaybackStatsListener
import androidx.media3.exoplayer.source.LoadEventInfo
import androidx.media3.exoplayer.source.MediaLoadData
import java.io.IOException
import java.util.concurrent.atomic.AtomicReference

private const val TAG = "CinplexSeek"

// Загрузчик и декодер работают на разных потоках. От предыдущего перехода
// могут ещё приходить данные, поэтому первый байт привязан к началу запроса.
internal class SeekTrace(private val id: Long, val start: Long, val type: String) {
    @Volatile
    var dispatchedAt = Long.MAX_VALUE
    var frameAt: Long? = null
    var readyPosition: Long? = null
    var moving = false
    var paused = false
    var audioAdvanced = false

    fun log(event: String, now: Long = SystemClock.elapsedRealtime()) {
        Log.i(TAG, "#$id +${now - start}ms $event")
    }
}

@OptIn(UnstableApi::class)
internal class Measurements(val journal: ReportJournal? = null) : AnalyticsListener {
    private val start = SystemClock.elapsedRealtime()
    private val audioStart = AudioStart(start)
    val filling = BufferActivity()
    val stats = PlaybackStatsListener(false, null)
    val buffer = SeekBuffer(BuildConfig.SEEK_BUFFER_MS)
    var speed: ReadSpeed? = null
    var frame by mutableStateOf("—")
    var sound by mutableStateOf("—")
    var dropped by mutableLongStateOf(0)
    var seeks by mutableLongStateOf(0)
    var lastSeek by mutableStateOf("—")
    var seekSound by mutableStateOf("—")
    var stalled by mutableStateOf(false)
    var videoDecoder by mutableStateOf<String?>(null)
        private set

    override fun onVideoDecoderInitialized(
        eventTime: AnalyticsListener.EventTime,
        decoderName: String,
        initializedTimestampMs: Long,
        initializationDurationMs: Long
    ) {
        videoDecoder = decoderName
        journal?.event("decoder", "type" to "video", "decoder" to decoderName, "elapsedMs" to initializationDurationMs)
    }

    override fun onVideoDecoderReleased(eventTime: AnalyticsListener.EventTime, decoderName: String) {
        videoDecoder = null
    }

    @Volatile
    var trace: SeekTrace? = null
        private set

    private val waitingForFrame = AtomicReference<SeekTrace>()
    private var latest: SeekTrace? = null

    private var check: SeekCheck? = null
    private var audioReady: Boolean? = null
    private var videoReady: Boolean? = null
    private var recover = false
    private var stopAt: Long? = null
    val pending get() = check != null

    fun playCommand(playing: Boolean, position: Long) {
        filling.interrupt()
        audioStart.expect(if (playing) "resume" else null, SystemClock.elapsedRealtime())
        journal?.event("play", "type" to "command", "paused" to !playing, "positionMs" to position)
    }

    fun audioChange(playing: Boolean) {
        filling.interrupt()
        audioStart.expect(if (playing) "track" else null, SystemClock.elapsedRealtime())
    }

    fun beginSeek(player: ExoPlayer, target: Long, hdrStart: Long? = null) {
        seeks++
        val type = if (hdrStart == null) "seek" else "hdr"
        filling.interrupt()
        audioStart.expect(if (player.playWhenReady) type else null, hdrStart ?: SystemClock.elapsedRealtime(), seeks)
        journal?.event(
            "seek",
            "type" to type,
            "seek" to seeks,
            "positionMs" to player.currentPosition,
            "targetMs" to target
        )
        stalled = false
        recover = false
        stopAt = null
        check = SeekCheck(target)
        buffer.pending = true
        startAttempt(player, target, type)
    }

    private fun startAttempt(player: ExoPlayer, target: Long, type: String) {
        waitingForFrame.set(null)
        lastSeek = "…"
        seekSound = "—"
        val current = SeekTrace(seeks, SystemClock.elapsedRealtime(), type)
        trace = current
        latest = current
        current.log(
            "$type from=${player.currentPosition} to=$target buffer=${player.totalBufferedDuration} " +
                "play=${player.playWhenReady} threshold=${BuildConfig.SEEK_BUFFER_MS}"
        )
        // Граница в очереди Media3 перед seekTo. При серии нажатий сначала
        // ещё может прийти кадр предыдущего, уже отменённого перехода.
        Handler(player.playbackLooper).post {
            current.dispatchedAt = SystemClock.elapsedRealtime()
            current.log("dispatch", current.dispatchedAt)
        }
    }

    override fun onRenderedFirstFrame(eventTime: AnalyticsListener.EventTime, output: Any, renderTimeMs: Long) {
        if (frame == "—") frame = (renderTimeMs - start).toString()
        val current = latest
        if (current == null) {
            journal?.event("frame", "elapsedMs" to (renderTimeMs - start), "seek" to seeks)
            return
        }
        if (renderTimeMs < current.dispatchedAt || current.frameAt != null) return
        journal?.event("frame", "elapsedMs" to (renderTimeMs - current.start), "seek" to seeks, "type" to current.type)
        current.frameAt = renderTimeMs
        lastSeek = (renderTimeMs - current.start).toString()
        if (!current.paused) waitingForFrame.set(current)
        current.log("frame buffer=${eventTime.totalBufferedDurationMs}", renderTimeMs)
    }

    // Время выдачи следующего кадра декодером. Физический вывод сверяем на ТВ.
    fun nextFrame(releaseTimeNs: Long) {
        val current = waitingForFrame.get() ?: return
        val first = current.frameAt ?: return
        val scheduled = SystemClock.elapsedRealtime() +
            if (releaseTimeNs == C.TIME_UNSET) 0 else (releaseTimeNs - System.nanoTime()) / 1_000_000
        if (scheduled <= first || !waitingForFrame.compareAndSet(current, null)) return
        current.log("nextFrame gap=${scheduled - first}", scheduled)
        journal?.event("nextFrame", "elapsedMs" to scheduled - first)
    }

    override fun onAudioPositionAdvancing(eventTime: AnalyticsListener.EventTime, playoutStartSystemTimeMs: Long) {
        val now = eventTime.realtimeMs
        val result = audioStart.advancing(now, latest?.dispatchedAt ?: 0)
        if (result == null) {
            journal?.event("audio", "type" to "unassigned")
            return
        }
        if (sound == "—" && result.type == "start") sound = result.elapsedMs.toString()
        journal?.event("audio", "elapsedMs" to result.elapsedMs, "type" to result.type, "seek" to result.seek)
        if (result.seek != seeks) return
        val current = latest ?: return
        current.audioAdvanced = true
        // Запоздалое сообщение старого AudioTrack при двух быстрых нажатиях.
        if (current.paused || current.readyPosition == null || seekSound != "—") return
        seekSound = (eventTime.realtimeMs - current.start).toString()
        current.log("audio", eventTime.realtimeMs)
    }

    override fun onRendererReadyChanged(
        eventTime: AnalyticsListener.EventTime,
        rendererIndex: Int,
        rendererTrackType: Int,
        isRendererReady: Boolean
    ) {
        val name = when (rendererTrackType) {
            C.TRACK_TYPE_AUDIO -> "audio".also { audioReady = isRendererReady }
            C.TRACK_TYPE_VIDEO -> "video".also { videoReady = isRendererReady }
            else -> return
        }
        trace?.log("renderer=$name ready=$isRendererReady buffer=${eventTime.totalBufferedDurationMs}")
        journal?.event(
            "renderer",
            "type" to name,
            "ready" to isRendererReady,
            "bufferMs" to eventTime.totalBufferedDurationMs
        )
    }

    override fun onDroppedVideoFrames(eventTime: AnalyticsListener.EventTime, count: Int, elapsedMs: Long) {
        dropped += count
        journal?.event(
            "dropped",
            "dropped" to count,
            "elapsedMs" to elapsedMs,
            "positionMs" to eventTime.currentPlaybackPositionMs
        )
    }

    override fun onPlayerError(eventTime: AnalyticsListener.EventTime, error: PlaybackException) {
        audioStart.expect(null, eventTime.realtimeMs)
        journal?.event(
            "error",
            "positionMs" to eventTime.currentPlaybackPositionMs,
            "code" to error.errorCodeName,
            "pending" to (error.cause is VideoDataPending)
        )
        trace?.log("error=${error.errorCodeName} pendingData=${error.cause is VideoDataPending}")
        buffer.pending = false
        check = null
        stopAt = null
        recover = false
        trace = null
        latest = null
        waitingForFrame.set(null)
    }

    override fun onLoadError(
        eventTime: AnalyticsListener.EventTime,
        loadEventInfo: LoadEventInfo,
        mediaLoadData: MediaLoadData,
        error: IOException,
        wasCanceled: Boolean
    ) {
        journal?.event(
            "loadError",
            "code" to error.javaClass.simpleName,
            "type" to if (wasCanceled) "cancelled" else "load",
            "positionMs" to eventTime.currentPlaybackPositionMs,
            "elapsedMs" to loadEventInfo.loadDurationMs,
            "bytes" to loadEventInfo.bytesLoaded
        )
    }

    fun sample(player: Player) {
        val active = check ?: return
        val current = trace ?: return
        val ready = player.playbackState == Player.STATE_READY
        if (ready) buffer.pending = false
        val pos = player.currentPosition
        if (ready && player.isPlaying && !current.moving) {
            val previous = current.readyPosition
            if (previous == null) {
                current.readyPosition = pos
            } else if (pos > previous) {
                current.moving = true
                current.log("moving pos=$pos")
            }
        }
        val now = SystemClock.elapsedRealtime()
        val buffered = player.totalBufferedDuration
        val canWatch = current.type != "hdr" && current.frameAt != null && player.playerError == null &&
            player.playWhenReady && player.playbackSuppressionReason == Player.PLAYBACK_SUPPRESSION_REASON_NONE
        val audioBlocked = canWatch && player.playbackState == Player.STATE_BUFFERING &&
            audioReady == false && videoReady == true &&
            player.currentTracks.isTypeSelected(C.TRACK_TYPE_AUDIO)
        val action = active.sample(
            now,
            pos,
            ready,
            player.isPlaying,
            !player.playWhenReady,
            audioBlocked,
            buffered,
            watchReady = canWatch
        )
        val reason = if (ready) "seekReady" else "seekAudio"
        if (active.stoppedMs >= 500 && stopAt == null) {
            stopAt = now - active.stoppedMs
            journal?.event(
                "stall",
                "type" to reason,
                "seek" to seeks,
                "positionMs" to pos,
                "targetMs" to active.target,
                "bufferMs" to buffered,
                "elapsedMs" to active.stoppedMs,
                "state" to player.playbackState,
                "playing" to player.isPlaying,
                "loading" to player.isLoading,
                "firstMs" to current.frameAt?.minus(current.start),
                "code" to if (current.audioAdvanced) "audioAdvanced" else "noAudioEvent",
                "audioReady" to audioReady,
                "videoReady" to videoReady,
                "dropped" to dropped
            )
        }
        recover = action == SeekCheck.Action.RECOVER
        when (action) {
            SeekCheck.Action.WAIT, SeekCheck.Action.RECOVER -> Unit
            SeekCheck.Action.STALLED -> if (!stalled) {
                stalled = true
                current.log("stalled after recovery reason=$reason")
                journal?.event(
                    "state",
                    "state" to player.playbackState,
                    "type" to "seekStalled",
                    "code" to reason,
                    "seek" to seeks,
                    "positionMs" to pos,
                    "bufferMs" to buffered,
                    "elapsedMs" to active.stoppedMs
                )
            }
            SeekCheck.Action.CONFIRM -> {
                current.paused = !player.playWhenReady
                val stopped = stopAt
                if (!current.paused && stopped != null) {
                    journal?.event(
                        "resumed",
                        "type" to current.type,
                        "seek" to seeks,
                        "positionMs" to pos,
                        "elapsedMs" to now - stopped
                    )
                }
                stopAt = null
                journal?.event(
                    "ready",
                    "type" to current.type,
                    "seek" to seeks,
                    "positionMs" to pos,
                    "bufferMs" to buffered,
                    "elapsedMs" to now - current.start,
                    "paused" to current.paused
                )
                current.log("confirmed pos=$pos playing=${player.isPlaying} buffer=${player.totalBufferedDuration}")
                if (current.paused) waitingForFrame.set(null)
                check = null
                stalled = false
                recover = false
                trace = null
            }
        }
    }

    // Только из опроса на главном потоке, вне обработчиков событий плеера.
    fun recoverIfNeeded(player: ExoPlayer) {
        if (!recover) return
        recover = false
        val active = check ?: return
        val now = SystemClock.elapsedRealtime()
        val pos = player.currentPosition
        val target = active.retryPosition(pos)
        journal?.event(
            "recover",
            "type" to if (player.playbackState == Player.STATE_READY) "seekReady" else "seekAudio",
            "seek" to seeks,
            "positionMs" to pos,
            "targetMs" to target,
            "bufferMs" to player.totalBufferedDuration,
            "elapsedMs" to active.stoppedMs
        )
        audioStart.expect("recover", now, seeks)
        check = active.retry()
        startAttempt(player, target, "recover")
        // Сброс рендереров и AudioSink в том же сеансе с теми же дорожками.
        // Повтор может потребовать заново запросить диапазон.
        player.seekTo(target)
    }

    override fun onPlaybackStateChanged(eventTime: AnalyticsListener.EventTime, state: Int) {
        journal?.event(
            "state",
            "state" to state,
            "positionMs" to eventTime.currentPlaybackPositionMs,
            "bufferMs" to eventTime.totalBufferedDurationMs
        )
        val name = when (state) {
            Player.STATE_READY -> "ready"
            Player.STATE_BUFFERING -> "buffering"
            Player.STATE_ENDED -> "ended"
            else -> "idle"
        }
        trace?.log("state=$name pos=${eventTime.currentPlaybackPositionMs} buffer=${eventTime.totalBufferedDurationMs}")
    }

    override fun onIsLoadingChanged(eventTime: AnalyticsListener.EventTime, isLoading: Boolean) {
        if (!isLoading) filling.interrupt()
    }

    override fun onIsPlayingChanged(eventTime: AnalyticsListener.EventTime, isPlaying: Boolean) {
        if (!isPlaying) filling.interrupt()
        journal?.event("play", "playing" to isPlaying, "positionMs" to eventTime.currentPlaybackPositionMs)
        trace?.log("playing=$isPlaying")
    }

    override fun onAudioUnderrun(
        eventTime: AnalyticsListener.EventTime,
        bufferSize: Int,
        bufferSizeMs: Long,
        elapsedSinceLastFeedMs: Long
    ) {
        journal?.event(
            "underrun",
            "positionMs" to eventTime.currentPlaybackPositionMs,
            "elapsedMs" to elapsedSinceLastFeedMs
        )
    }

    fun readiness() = arrayOf("audioReady" to audioReady, "videoReady" to videoReady)
}
