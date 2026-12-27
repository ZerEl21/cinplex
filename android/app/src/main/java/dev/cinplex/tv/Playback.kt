package dev.cinplex.tv

import android.os.SystemClock
import android.view.KeyEvent
import android.view.SurfaceView
import android.view.ViewGroup
import androidx.activity.compose.BackHandler
import androidx.annotation.OptIn
import androidx.compose.foundation.background
import androidx.compose.foundation.basicMarquee
import androidx.compose.foundation.focusable
import androidx.compose.foundation.layout.Arrangement
import androidx.compose.foundation.layout.Box
import androidx.compose.foundation.layout.Column
import androidx.compose.foundation.layout.Row
import androidx.compose.foundation.layout.fillMaxSize
import androidx.compose.foundation.layout.fillMaxWidth
import androidx.compose.foundation.layout.padding
import androidx.compose.foundation.layout.width
import androidx.compose.runtime.Composable
import androidx.compose.runtime.LaunchedEffect
import androidx.compose.runtime.getValue
import androidx.compose.runtime.key
import androidx.compose.runtime.mutableLongStateOf
import androidx.compose.runtime.mutableStateOf
import androidx.compose.runtime.remember
import androidx.compose.runtime.setValue
import androidx.compose.ui.Modifier
import androidx.compose.ui.focus.FocusRequester
import androidx.compose.ui.focus.focusRequester
import androidx.compose.ui.graphics.Color
import androidx.compose.ui.input.key.onPreviewKeyEvent
import androidx.compose.ui.platform.LocalContext
import androidx.compose.ui.text.style.TextOverflow
import androidx.compose.ui.unit.IntSize
import androidx.compose.ui.unit.dp
import androidx.compose.ui.unit.sp
import androidx.compose.ui.viewinterop.AndroidView
import androidx.core.view.doOnAttach
import androidx.core.view.doOnLayout
import androidx.lifecycle.Lifecycle
import androidx.lifecycle.compose.LifecycleEventEffect
import androidx.lifecycle.compose.LifecycleStartEffect
import androidx.media3.common.C
import androidx.media3.common.MediaItem
import androidx.media3.common.PlaybackException
import androidx.media3.common.Player
import androidx.media3.common.Tracks
import androidx.media3.common.util.UnstableApi
import androidx.media3.datasource.DataSource
import androidx.media3.exoplayer.DefaultLoadControl
import androidx.media3.exoplayer.ExoPlayer
import androidx.media3.exoplayer.LoadControl
import androidx.media3.exoplayer.source.ClippingMediaSource
import androidx.media3.exoplayer.source.ConcatenatingMediaSource2
import androidx.media3.exoplayer.source.MediaSource
import androidx.media3.exoplayer.source.ProgressiveMediaSource
import androidx.media3.exoplayer.trackselection.ExoTrackSelection
import androidx.media3.exoplayer.upstream.DefaultLoadErrorHandlingPolicy
import androidx.media3.exoplayer.upstream.LoadErrorHandlingPolicy
import androidx.media3.extractor.DefaultExtractorsFactory
import androidx.media3.ui.PlayerView
import androidx.tv.material3.Text
import java.io.IOException
import java.util.Locale
import kotlinx.coroutines.Dispatchers
import kotlinx.coroutines.delay
import kotlinx.coroutines.withContext

@OptIn(UnstableApi::class)
private class VideoLoadPolicy : DefaultLoadErrorHandlingPolicy() {
    // Сервер уже подождал записи фрагмента. Для сетевых ошибок оставляем повторы Media3.
    override fun getRetryDelayMsFor(loadErrorInfo: LoadErrorHandlingPolicy.LoadErrorInfo): Long =
        when (loadErrorInfo.exception) {
            is VideoDataPending, is DiscDvException -> C.TIME_UNSET
            else -> super.getRetryDelayMsFor(loadErrorInfo)
        }
}

@OptIn(UnstableApi::class)
private class PlaybackLoadControl(heavyStart: Boolean, private val seek: SeekBuffer, private val targetBytes: Int) :
    DefaultLoadControl() {
    private val startup = if (heavyStart) StartupBuffer() else null

    override fun calculateTargetBufferBytes(
        parameters: LoadControl.Parameters,
        trackSelections: Array<out ExoTrackSelection?>
    ): Int = targetBytes

    override fun shouldStartPlayback(parameters: LoadControl.Parameters): Boolean {
        if (!super.shouldStartPlayback(parameters)) {
            return seek.canResume(parameters.bufferedDurationUs, parameters.rebuffering, parameters.playbackSpeed)
        }
        return startup?.shouldWait(
            parameters.playbackPositionUs,
            parameters.bufferedDurationUs,
            parameters.rebuffering
        ) { super.shouldContinueLoading(parameters) } != true
    }
}

@OptIn(UnstableApi::class)
private data class ActivePlayback(
    val player: ExoPlayer,
    val metrics: Measurements,
    val hdr: HdrPlayback,
    val audio: AudioOutput,
    val selection: PlaybackTracks,
    val network: NetworkBuffer?
) {
    // Уход с экрана может начаться раньше отмены LaunchedEffect и освобождения плеера.
    var closing = false
}

@OptIn(UnstableApi::class)
@Composable
internal fun Playback(state: PlaybackState, home: HomeTransport?, close: () -> Unit) {
    val video = state.video
    if (video == null) {
        val saved = checkNotNull(state.pending)
        BackHandler(onBack = close)
        Loading()
        LaunchedEffect(saved) {
            try {
                val file = withContext(Dispatchers.IO) {
                    ClientApi(checkNotNull(home)).resume(saved.variant, saved.version)
                }
                if (!state.restore(file)) close()
            } catch (_: IOException) {
                close()
            }
        }
        return
    }
    val tracker = state.tracker
    val context = LocalContext.current
    var current by remember { mutableStateOf<ActivePlayback?>(null) }

    fun snapshot(player: Player, metrics: Measurements, hdr: HdrPlayback) {
        metrics.sample(player)
        if (hdr.unconfirmed) return
        val ready = player.playbackState == Player.STATE_READY && !metrics.pending
        tracker?.sample(player.currentPosition, player.duration, ready, player.isPlaying)
        if (ready) state.position = tracker?.position ?: player.currentPosition
    }

    fun exit() {
        if (current?.closing == true) return
        current?.closing = true
        val player = current?.player
        current?.let { (active, metrics, hdr) -> snapshot(active, metrics, hdr) }
        tracker?.finish(
            ended = player?.playbackState == Player.STATE_ENDED,
            failed = player?.playerError != null || current?.hdr?.unconfirmed == true
        )
        close()
    }
    BackHandler { exit() }
    LifecycleEventEffect(Lifecycle.Event.ON_PAUSE) {
        current?.takeUnless { it.closing }?.let { active ->
            snapshot(active.player, active.metrics, active.hdr)
            active.player.pause()
        }
    }
    LifecycleStartEffect(video) {
        val position = state.position
        val metrics = Measurements(home?.journal)
        val hdr = HdrPlayback(context, home, video)
        val audio = AudioOutput(AudioSettings.read(context), home?.journal)
        val selection = PlaybackTracks(context, video.trackKey(home?.progressKey))
        val builder = videoPlayerBuilder(context, video, hdr, audio.settings).setTrackSelector(selection)
        val network = home?.let { NetworkBuffer.read(context) }
        if (network != null) {
            home.journal.source(video, network, audio.mode, hdr, position)
            builder.setLoadControl(
                PlaybackLoadControl(StartupBuffer.applies(video, position), metrics.buffer, network.targetBytes)
            )
        }
        val player = builder.build().apply {
            audio.attach(this)
            addAnalyticsListener(hdr)
            addAnalyticsListener(metrics)
            addAnalyticsListener(metrics.stats)
            addVideoFrameMetadataListener { _, releaseTimeNs, _, _ -> metrics.nextFrame(releaseTimeNs) }
            if (home == null) {
                require(video.uri.startsWith("asset:///"))
                setMediaItem(MediaItem.fromUri(video.uri), position)
            } else {
                val speed = ReadSpeed(SystemClock.elapsedRealtime())
                metrics.speed = speed
                setMediaSource(video.source(home, speed, metrics, requireNotNull(network).block, hdr.disc), position)
            }
            playWhenReady = state.takeAutoPlay()
            addListener(
                object : Player.Listener {
                    override fun onEvents(player: Player, events: Player.Events) {
                        if (current?.player !== player || current?.closing == true) return
                        snapshot(player, metrics, hdr)
                        val paused = events.contains(Player.EVENT_PLAY_WHEN_READY_CHANGED) && !player.playWhenReady
                        when {
                            player.playbackState == Player.STATE_ENDED -> {
                                tracker?.finish(ended = true, failed = hdr.unconfirmed)
                                close()
                            }
                            paused || events.contains(Player.EVENT_PLAYER_ERROR) -> tracker?.save()
                        }
                    }
                }
            )
            prepare()
        }
        val active = ActivePlayback(player, metrics, hdr, audio, selection, network)
        current = active
        onStopOrDispose {
            active.closing = true
            home?.journal?.event("exit", "positionMs" to player.currentPosition)
            snapshot(player, metrics, hdr)
            tracker?.background()
            current = null
            player.release()
        }
    }

    current?.let { active ->
        // Между STOP и START Compose может пропустить кадр с current == null.
        // Новый PlayerView должен заново получить фокус и состояние паузы.
        key(active.player) {
            PlayerScreen(video, home, active, tracker, ::exit) { snapshot(active.player, active.metrics, active.hdr) }
        }
    }
}

@OptIn(UnstableApi::class)
private fun Video.source(
    home: HomeTransport,
    speed: ReadSpeed,
    metrics: Measurements,
    block: ReadBlock,
    disc: DiscDvPlan?
): MediaSource {
    fun original(file: Video): MediaSource {
        val extractors = if (file.transportStream) {
            DiscStreams(disc, home.journal) { paired -> home.clipIndex(file, paired) }
        } else {
            DefaultExtractorsFactory()
        }
        val input = DataSource.Factory { VideoDataSource(home, file, speed, block) { metrics.trace } }
        return ProgressiveMediaSource.Factory(input, extractors)
            .setLoadErrorHandlingPolicy(VideoLoadPolicy())
            .createMediaSource(MediaItem.fromUri(file.uri))
    }

    val plan = montage ?: return original(this)
    val movie = ConcatenatingMediaSource2.Builder()
    // У каждого вхождения собственные границы. Одно окно сохраняет общие
    // позицию, перемотку и событие конца фильма даже при повторении клипа.
    for (part in plan.parts) {
        val clip = original(Video(name, part.uri, transportStream = true))
        val source = ClippingMediaSource.Builder(clip)
            .setStartPositionUs(part.start45 * 1000 / 45)
            .setEndPositionUs((part.start45 + part.duration45) * 1000 / 45)
            .build()
        movie.add(source, ((part.duration45 + 22) / 45).coerceAtLeast(1))
    }
    return movie.build()
}

internal fun clock(ms: Long): String {
    if (ms < 0) return "—"
    val s = ms / 1000
    return "%02d:%02d:%02d".format(Locale.ROOT, s / 3600, s / 60 % 60, s % 60)
}

@OptIn(UnstableApi::class)
@Composable
private fun PlayerScreen(
    video: Video,
    home: HomeTransport?,
    active: ActivePlayback,
    tracker: WatchTracker?,
    exit: () -> Unit,
    snapshot: () -> Unit
) {
    val (player, metrics, hdr, audio, selection, network) = active
    val surface = remember { FocusRequester() }
    val controls = remember(player) { PlayerControls(paused = !player.playWhenReady) }
    val seek = remember { SeekGesture() }
    var hint by remember { mutableStateOf<SeekHint?>(null) }
    var held by remember { mutableStateOf(false) }
    var showBar by remember { mutableStateOf(false) }
    var flash by remember { mutableStateOf<Boolean?>(null) }
    var interaction by remember { mutableLongStateOf(0) }
    var position by remember { mutableLongStateOf(player.currentPosition) }
    var duration by remember { mutableLongStateOf(player.duration) }
    var playing by remember { mutableStateOf(player.playWhenReady) }
    var seekable by remember { mutableStateOf(false) }
    var buffered by remember { mutableLongStateOf(0) }
    var mbps by remember { mutableStateOf<Long?>(null) }
    var status by remember { mutableStateOf("") }
    var notice by remember { mutableStateOf("") }
    var tracks by remember { mutableStateOf(Tracks.EMPTY) }
    var heading by remember { mutableStateOf(video.heading ?: PlaybackHeading(fileHeading(video.name))) }
    var logo by remember { mutableStateOf<Artwork?>(null) }
    var marking by remember { mutableStateOf(home?.journal?.recording == true) }

    LaunchedEffect(video) {
        surface.requestFocus()
        if (home == null) return@LaunchedEffect
        if (video.heading == null && video.variantId != null) {
            try {
                withContext(Dispatchers.IO) { ClientApi(home).playbackHeading(video.variantId) }?.let { heading = it }
            } catch (_: IOException) {
                // На старом сервере, при потере сети или отсутствии карточки останется имя файла.
            }
        }
        heading.logo?.let { logo = ArtworkStore(home::image, IntSize.Zero).load(it, ArtKind.LOGO) }
    }

    val m2ts = video.transportStream || video.montage != null
    val sound = remember(tracks, video) { tracks.menu(C.TRACK_TYPE_AUDIO, video.analysis?.audio, m2ts) }
    val captions = remember(tracks, video) { tracks.menu(C.TRACK_TYPE_TEXT, video.analysis?.subtitles, m2ts) }
    val modes = hdr.modes
    val buttons = remember(modes, seekable, hdr.pending) {
        HudButton.entries.filter { it != HudButton.HDR || modes.isNotEmpty() && (seekable || hdr.pending) }
    }
    val options = when (controls.button) {
        HudButton.SUBTITLES -> captions.options
        HudButton.AUDIO -> sound.options
        HudButton.HDR -> modes.map { mode ->
            HudOption(mode.title, hdr.options?.autoLabel.takeIf { mode == HdrMode.AUTO }, hdr.selected == mode)
        }
        else -> emptyList()
    }
    LaunchedEffect(buttons, controls.button) {
        if (controls.button != null && controls.button !in buttons && !hdr.pending) {
            controls.closeMenu()
            controls.move(0, 1, buttons, 0)
        }
    }
    LaunchedEffect(controls.menu, options.size) {
        if (controls.menu != null && (controls.row ?: 0) >= options.size) {
            controls.open(options.indexOfFirst { it.selected })
        }
    }

    fun cancelSeek() {
        held = false
        hint = null
        showBar = false
        seek.cancel()
    }

    fun readFailed(): Boolean {
        val error = player.playerError ?: return false
        if (network == null || error.cause is VideoDataPending) return false
        return when (error.errorCode) {
            PlaybackException.ERROR_CODE_IO_UNSPECIFIED,
            PlaybackException.ERROR_CODE_IO_NETWORK_CONNECTION_FAILED,
            PlaybackException.ERROR_CODE_IO_NETWORK_CONNECTION_TIMEOUT -> true
            else -> false
        }
    }

    BackHandler {
        if (controls.visible || held) {
            interaction++
            flash = null
            cancelSeek()
            if (controls.menu != null) controls.closeMenu() else controls.hide()
        } else {
            exit()
        }
    }
    val timeout = controls.timeout(playing && !held && !hdr.pending)
    LaunchedEffect(timeout, interaction) {
        if (timeout != null) {
            delay(timeout)
            controls.hide()
        }
    }
    LaunchedEffect(flash) {
        if (flash != null) {
            delay(1_000)
            flash = null
        }
    }
    LaunchedEffect(hdr.notice) {
        notice = hdr.notice
    }
    LaunchedEffect(notice) {
        if (notice.isNotEmpty()) {
            delay(4_000)
            notice = ""
        }
    }
    LaunchedEffect(held, interaction) {
        if (held) {
            while (held) {
                delay(50)
                seek.preview(SystemClock.uptimeMillis())?.let { hint = hint?.copy(target = it) }
            }
        } else if (showBar) {
            delay(800)
            hint = null
            delay(900)
            showBar = false
        }
    }
    LaunchedEffect(player) {
        var loadingSince: Long? = null
        val report = home?.let { PlaybackReport(it.journal, metrics) }
        while (!active.closing) {
            snapshot()
            hdr.check(player, metrics, tracker?.position)
            metrics.recoverIfNeeded(player)
            val now = SystemClock.elapsedRealtime()
            position = player.currentPosition
            duration = player.duration
            playing = player.playWhenReady
            seekable = player.isCurrentMediaItemSeekable
            buffered = player.totalBufferedDuration
            mbps = metrics.speed?.sample(now)
            report?.sample(player, now, hdr.pending)
            marking = home?.journal?.recording == true
            tracks = player.currentTracks
            if (player.playerError != null && showBar) cancelSeek()
            loadingSince = if (player.playbackState == Player.STATE_BUFFERING) loadingSince ?: now else null
            status = when {
                hdr.pending -> "Переключаем изображение…"
                player.playerError?.cause is VideoDataPending -> "Фрагмент ещё не загружен. Назад — к файлу"
                readFailed() -> "Не удалось прочитать видео с сервера. ОК — к файлу"
                player.playerError != null -> "Ошибка плеера • ${player.playerError?.errorCodeName}    Назад — к файлу"
                metrics.stalled -> "Воспроизведение остановилось. Смените дорожку или повторите перемотку"
                loadingSince != null && now - loadingSince >= 500 -> "Загрузка…"
                else -> ""
            }
            delay(if (metrics.pending || hdr.pending) 50 else 250)
        }
    }

    fun select() {
        val button = controls.button
        val row = controls.row
        when {
            button == null -> {
                playing = controls.toggle(player.playWhenReady)
                if (playing != player.playWhenReady) metrics.playCommand(playing, player.currentPosition)
                player.playWhenReady = playing
                flash = playing
            }
            row == null -> controls.open(options.indexOfFirst { it.selected })
            else -> {
                if (button != HudButton.INFO) {
                    if (button == HudButton.AUDIO && options.getOrNull(row)?.selected != true) {
                        metrics.audioChange(player.playWhenReady)
                    }
                    home?.journal?.event(
                        "track",
                        "type" to button.name,
                        "mode" to if (button == HudButton.HDR) modes.getOrNull(row)?.name else null,
                        "selected" to row,
                        "positionMs" to player.currentPosition
                    )
                }
                when (button) {
                    HudButton.AUDIO -> selection.audio.select(row + 1, options.size)
                    HudButton.SUBTITLES -> selection.subtitles.select(row, options.size - 1)
                    HudButton.HDR -> modes.getOrNull(row)?.let {
                        snapshot()
                        hdr.select(it, player, metrics)
                    }
                    HudButton.INFO -> if (home?.journal?.recording == true) {
                        home.journal.event("mark", "positionMs" to player.currentPosition, "bufferMs" to buffered)
                        notice = "Отметка в журнале · ${hudTime(player.currentPosition)}"
                    } else {
                        Unit
                    }
                }
                controls.closeMenu()
            }
        }
    }

    fun scrub(event: KeyEvent, direction: Int) {
        when {
            event.isCanceled -> cancelSeek()
            event.action == KeyEvent.ACTION_DOWN -> {
                if (event.repeatCount != 0 || !player.isCurrentMediaItemSeekable) return
                val point = seek.press(
                    direction,
                    event.eventTime,
                    player.currentPosition,
                    player.duration,
                    controls.timeline
                ) ?: return
                flash = null
                hint = SeekHint(seek.origin, point, direction > 0, event.downTime)
                held = true
                showBar = true
            }
            event.action == KeyEvent.ACTION_UP -> {
                val point = seek.release(direction, event.eventTime) ?: return
                held = false
                if (!player.isCurrentMediaItemSeekable || player.duration <= 0) return cancelSeek()
                val destination = point.coerceAtMost(player.duration - 1)
                hint = hint?.copy(target = point, released = true)
                if (destination != player.currentPosition) {
                    metrics.beginSeek(player, destination)
                    tracker?.seek()
                    player.seekTo(destination)
                    position = destination
                }
            }
        }
    }

    fun remote(event: KeyEvent): Boolean {
        val code = event.keyCode
        val down = event.action == KeyEvent.ACTION_DOWN
        val mediaKey = code == KeyEvent.KEYCODE_MEDIA_PLAY_PAUSE
        val dx = when (code) {
            KeyEvent.KEYCODE_DPAD_LEFT -> -1
            KeyEvent.KEYCODE_DPAD_RIGHT -> 1
            else -> 0
        }
        val dy = when (code) {
            KeyEvent.KEYCODE_DPAD_UP -> -1
            KeyEvent.KEYCODE_DPAD_DOWN -> 1
            else -> 0
        }
        if (!event.isSelectKey && !mediaKey && dx == 0 && dy == 0) return false
        if (active.closing || hdr.pending) return true
        // Удержание той же стрелки не должно сразу переносить фокус на шкалу или кнопки.
        if (dy != 0 && event.repeatCount > 0 && controls.menu == null) return true
        if (readFailed() && event.isSelectKey) {
            if (event.action == KeyEvent.ACTION_UP && !event.isCanceled) exit()
            return true
        }
        if (dx != 0 && controls.canSeek) {
            if (event.repeatCount == 0) interaction++
            scrub(event, dx)
        } else if (down && !event.isCanceled) {
            interaction++
            cancelSeek()
            if (event.isSelectKey || mediaKey) {
                if (event.repeatCount == 0) {
                    if (mediaKey) controls.hide()
                    select()
                }
            } else {
                flash = null
                controls.move(dx, dy, buttons, options.size)
            }
        }
        return true
    }

    Box(
        Modifier.fillMaxSize().background(Color.Black)
            .onPreviewKeyEvent { remote(it.nativeKeyEvent) }
            .focusRequester(surface).focusable()
    ) {
        if (!hdr.resettingOutput) {
            key(player, hdr.outputId) {
                val id = hdr.outputId
                AndroidView(
                    factory = { context ->
                        PlayerView(context).apply {
                            useController = false
                            descendantFocusability = ViewGroup.FOCUS_BLOCK_DESCENDANTS
                            isFocusable = false
                            this.player = player
                            val view = videoSurfaceView as? SurfaceView
                            if (view != null) {
                                hdr.bind(id, view.holder)
                                if (id != 0) {
                                    // На паузе HUD может долго не перерисовываться. После размещения
                                    // нового слоя запрашиваем проход pre-draw у самого окна Android.
                                    view.doOnAttach { it.rootView.requestLayout() }
                                    view.doOnLayout { it.rootView.postInvalidateOnAnimation() }
                                }
                            }
                        }
                    },
                    modifier = Modifier.fillMaxSize(),
                    update = {
                        it.player = player
                        it.keepScreenOn = playing && player.playbackState != Player.STATE_ENDED
                        // При открытом списке оставляем титрам свободную левую часть кадра.
                        val inset = if (controls.menu == null) 0 else (it.width * .52f).toInt()
                        it.subtitleView?.setPadding(0, 0, inset, 0)
                        it.subtitleView?.setBottomPaddingFraction(
                            when {
                                controls.visible -> .26f
                                showBar -> .14f
                                else -> .08f
                            }
                        )
                    },
                    onRelease = {
                        (it.videoSurfaceView as? SurfaceView)?.let { view -> hdr.unbind(view.holder) }
                        it.player = null
                    }
                )
            }
        }
        val label = remember(tracks, hdr.displayed) { tracks.videoLabel(video.analysis, hdr.displayed) }
        val length = duration.takeIf { it > 0 } ?: video.analysis?.durationMs ?: -1
        PlayerHud(
            HudMedia(heading, logo, label, sound.selected?.format, length),
            controls, buttons, options,
            if (controls.button == HudButton.SUBTITLES) captions.emptyMessage else sound.emptyMessage,
            position, hint, showBar, flash, status.ifEmpty { notice }
        ) {
            Diagnostics(video, active, label, sound.selected?.title, buffered, mbps)
            if (marking) {
                Text(
                    "ОК  ·  Отметить проблему",
                    Modifier.padding(horizontal = 12.dp),
                    color = Lilac,
                    fontSize = 13.sp
                )
            }
        }
    }
}

@OptIn(UnstableApi::class)
@Composable
private fun Diagnostics(
    video: Video,
    active: ActivePlayback,
    label: String,
    sound: String?,
    buffered: Long,
    mbps: Long?
) {
    val (_, metrics, hdr, audio, _, network) = active
    val info = video.analysis
    val source = listOfNotNull(
        info?.container,
        info?.sourceDolbyVision(),
        when {
            info?.hdr10Plus == true -> "HDR10+"
            info?.hdr10 == true -> "HDR10"
            else -> null
        },
        info?.fps?.let { "$it кадр/с" },
        video.totalBitRate?.let { "${it / 1_000_000} Мбит/с" }
    ).joinToString("  ·  ")
    val stats = metrics.stats.playbackStats
    Column(
        Modifier.fillMaxWidth().padding(horizontal = 12.dp, vertical = 6.dp),
        verticalArrangement = Arrangement.spacedBy(3.dp)
    ) {
        DiagnosticLine("Исходник", source.ifEmpty { video.name.substringAfterLast('.', "—").uppercase(Locale.ROOT) })
        DiagnosticLine("Видео", label)
        val format = active.player.videoFormat
        val decoderStream = hdr.displayed?.description ?: info?.takeIf { it.dvSeparate && hdr.disc == null }
            ?.hdrBadge(format?.width, format?.height)?.let { "HEVC · $it · без второй дорожки DV" }
        decoderStream?.let { DiagnosticLine("Поток декодера", it) }
        DiagnosticLine("Декодер", metrics.videoDecoder)
        DiagnosticLine("Звук", sound)
        DiagnosticLine("Декодер", audio.decoder.takeIf { sound != null })
        DiagnosticLine("Режим", audio.settings.title)
        DiagnosticLine("AudioTrack", audio.status.removePrefix("В Android — "))
        if (network != null) {
            DiagnosticLine("HTTPS", "Оригинал  ·  блок ${network.block.title}")
            DiagnosticLine("Чтение за 5 с", mbps?.let { "$it Мбит/с" })
        }
        val limit = network?.let { "  ·  лимит ${it.targetMiB} МиБ" }.orEmpty()
        DiagnosticLine("Буфер", hudTime(buffered) + limit)
        DiagnosticLine("Пропуск кадров", metrics.dropped.toString())
        if (stats != null) {
            DiagnosticLine("Дозагрузки", "${stats.totalRebufferCount}  ·  ${stats.totalRebufferTimeMs} мс")
        }
        DiagnosticLine("Старт", "Кадр ${metrics.frame} мс  ·  звук ${metrics.sound} мс")
        if (metrics.seeks > 0) {
            DiagnosticLine("Переход №${metrics.seeks}", "Кадр ${metrics.lastSeek} мс  ·  звук ${metrics.seekSound} мс")
        }
        if (hdr.notice.isNotEmpty()) Text(hdr.notice, fontSize = 11.sp, color = Lilac)
    }
}

@Composable
private fun DiagnosticLine(label: String, value: String?) {
    Row(horizontalArrangement = Arrangement.spacedBy(8.dp)) {
        Text(label, Modifier.width(102.dp), color = Lilac, fontSize = 11.sp, lineHeight = 14.sp)
        Text(
            value?.ifBlank { null } ?: "—",
            Modifier.basicMarquee(),
            fontSize = 11.sp,
            lineHeight = 14.sp,
            maxLines = 1,
            overflow = TextOverflow.Ellipsis
        )
    }
}
