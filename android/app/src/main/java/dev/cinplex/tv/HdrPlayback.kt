package dev.cinplex.tv

import android.content.Context
import android.os.SystemClock
import android.util.Log
import android.view.Display
import android.view.Surface
import android.view.SurfaceHolder
import androidx.annotation.OptIn
import androidx.compose.runtime.getValue
import androidx.compose.runtime.mutableIntStateOf
import androidx.compose.runtime.mutableStateOf
import androidx.compose.runtime.setValue
import androidx.core.content.edit
import androidx.media3.common.MimeTypes
import androidx.media3.common.Player
import androidx.media3.common.util.UnstableApi
import androidx.media3.exoplayer.ExoPlaybackException
import androidx.media3.exoplayer.ExoPlayer
import androidx.media3.exoplayer.analytics.AnalyticsListener

// Один экземпляр на плеер. Выбор хранится отдельно от общего прогресса фильма.
@OptIn(UnstableApi::class)
internal class HdrPlayback(context: Context, home: HomeTransport?, video: Video) :
    AnalyticsListener,
    SurfaceHolder.Callback {
    private val key = if (home != null && video.variantId != null) "${home.progressKey}.${video.variantId}" else null
    val journal = home?.journal
    private val preferences = key?.let { context.getSharedPreferences("image-v1", Context.MODE_PRIVATE) }
    var selected by mutableStateOf(HdrMode.stored(preferences?.getString(key, null)))
        private set
    var options by mutableStateOf<HdrOptions?>(null)
        private set
    val dv7 = Dv7Settings.read(context)
    val disc = video.discDvPlan()?.takeIf {
        val types = context.hdrTypes()
        Display.HdrCapabilities.HDR_TYPE_DOLBY_VISION in types && Display.HdrCapabilities.HDR_TYPE_HDR10 in types
    }

    // В карточке и «Исходнике» остаётся исходный анализ. Для рендерера
    // подтверждённая пара имеет тот же формат, что одна дорожка P7 в MKV.
    val decoderAnalysis = video.analysis?.let { if (disc != null) it.copy(dvSeparate = false) else it }
    private val sourceDv = video.analysis?.dolbyVision == true
    private val layer = decoderAnalysis?.confirmedDv7
    private var stream by mutableStateOf<HdrStream?>(null)
    val displayed get() = stream.takeIf { frame && !unconfirmed }
    var notice by mutableStateOf("")
        private set
    private var change by mutableStateOf<HdrChange?>(null)
    val unconfirmed get() = change != null
    val pending get() = unconfirmed && change?.phase != HdrPhase.LATE
    val modes get() = if (change?.phase == HdrPhase.LATE) emptyList() else options?.modes.orEmpty()
    val resettingOutput get() = change?.phase == HdrPhase.RESET
    var outputId by mutableIntStateOf(0)
        private set
    private val output = HdrOutput()
    private var screen: SurfaceHolder? = null
    private val surface get() = screen?.surface?.takeIf { it.isValid }
    private var frame by mutableStateOf(false)
    private var generation = 0

    // Читается и изменяется только в потоке Media3 после создания плеера.
    data class Request(val id: Int, val mode: HdrMode, val forceBase: Boolean = false)
    var request = Request(0, selected)
        private set

    fun bind(id: Int, holder: SurfaceHolder) {
        if (id != outputId) return
        screen = holder
        holder.addCallback(this)
        if (id != 0) Log.i("CinplexHdr", "#$id view")
    }

    fun unbind(holder: SurfaceHolder) {
        holder.removeCallback(this)
        if (holder !== screen) return
        screen = null
        frame = false
    }

    override fun surfaceCreated(holder: SurfaceHolder) {
        if (holder === screen && unconfirmed) {
            Log.i("CinplexHdr", "#$generation created=${System.identityHashCode(holder.surface)}")
        }
    }

    override fun surfaceDestroyed(holder: SurfaceHolder) {
        if (holder === screen) frame = false
        if (unconfirmed) Log.i("CinplexHdr", "#$generation destroyed=${System.identityHashCode(holder.surface)}")
    }

    override fun surfaceChanged(holder: SurfaceHolder, format: Int, width: Int, height: Int) = Unit

    fun attached(target: Surface?) {
        output.attached(target)
        if (target == null) frame = false
        if (unconfirmed) {
            Log.i("CinplexHdr", "#$generation rendererSurface=${System.identityHashCode(target)}")
        }
    }

    fun initialized(id: Int, choices: HdrOptions?, input: HdrStream?, decoder: String, initializedAt: Long) {
        if (id != generation) return
        output.initialized(initializedAt)
        frame = false
        stream = input
        val mode = input?.mode
        journal?.event("hdr", "mode" to mode?.name, "type" to input?.dv?.toString(), "decoder" to decoder)
        options = choices
        if (!unconfirmed && choices != null) {
            if (selected !in choices.modes && !choices.manualBase(selected)) selected = HdrMode.AUTO
            if (sourceDv && mode == choices.base && !choices.manualBase(selected)) {
                notice = fallbackNotice(mode)
                // После отказа DV оба варианта HEVC по-прежнему доступны.
                options = choices.copy(dv = null)
                selected = HdrMode.AUTO
            } else if (choices.resolve(selected) != mode) {
                notice = "Выбранный режим недоступен. Используется ${mode?.title}"
                options = null
            }
        }
        if (input != null) {
            journal?.dv(
                "Started",
                "mode" to input.mode.name,
                "decoder" to decoder,
                "output" to input.dv?.name,
                "code" to if (modes.isNotEmpty()) "switch" else "single"
            )
        }
        if (mode != null || pending) Log.i("CinplexHdr", "#$id decoder=$decoder mode=$mode path=${input?.dv}")
    }

    private fun fallbackNotice(base: HdrMode): String = when {
        disc?.bypass == true -> "Dolby Vision с диска недоступен. Используется ${base.title}"
        layer == null -> "Dolby Vision недоступен. Используется ${base.title}"
        dv7.convert(layer) -> "Не удалось воспроизвести Dolby Vision 8.1. Используется ${base.title}"
        else -> "Dolby Vision 7 $layer недоступен. Используется ${base.title}. Попробуйте преобразование $layer в 8.1."
    }

    override fun onRenderedFirstFrame(eventTime: AnalyticsListener.EventTime, output: Any, renderTimeMs: Long) {
        if (!this.output.accepts(surface, output, renderTimeMs)) return
        if (unconfirmed) Log.i("CinplexHdr", "#$generation frame surface=${System.identityHashCode(output)}")
        frame = true
    }

    private fun save(mode: HdrMode) {
        selected = mode
        if (key == null || preferences == null) return
        preferences.edit {
            if (mode == HdrMode.AUTO) remove(key) else putString(key, mode.name)
        }
    }

    fun select(mode: HdrMode, player: ExoPlayer, metrics: Measurements) {
        val choices = options ?: return
        if (unconfirmed || metrics.pending || !frame || !player.isCurrentMediaItemSeekable ||
            player.playbackState != Player.STATE_READY || mode !in choices.modes
        ) {
            return
        }
        notice = ""
        val transition = choices.transition(mode, stream?.mode, isXiaomiBox())
        if (transition == HdrTransition.KEEP) {
            save(mode)
            player.createMessage { _, _ -> request = request.copy(mode = mode) }.send()
            return
        }
        val next = HdrChange(
            mode,
            selected,
            player.currentPosition,
            SystemClock.elapsedRealtime(),
            resetOutput = transition == HdrTransition.RESET_OUTPUT
        )
        switch(next, player, metrics)
    }

    private fun switch(next: HdrChange, player: ExoPlayer, metrics: Measurements) {
        change = next
        frame = false
        output.reset()
        stream = null
        generation++
        Log.i(
            "CinplexHdr",
            "#$generation request=${next.choice} rollback=${next.rollback} pos=${next.position} reset=${next.resetOutput}"
        )
        // На Xiaomi старый видеослой оставлял SDR при переходе в HDR10
        // и чёрный экран при возврате в DV, даже когда Media3 сообщала о кадре.
        if (next.resetOutput) {
            outputId = generation
            screen = null
            player.stop()
            return
        }
        applyMode(next, player, metrics)
    }

    private fun applyMode(next: HdrChange, player: ExoPlayer, metrics: Measurements) {
        val command = Request(generation, next.choice, next.forceBase)
        if (next.resetOutput) {
            Log.i("CinplexHdr", "#$generation prepare surface=${System.identityHashCode(surface)}")
        }
        // Команда и переход идут в одну очередь. Замена кодека произойдёт
        // при возврате потока к ключевому кадру, а не посреди группы кадров.
        player.createMessage { _, _ -> request = command }.send()
        val prepare = player.playbackState == Player.STATE_IDLE
        val target = if (prepare) next.position else next.target(player.currentPosition, player.duration)
        metrics.beginSeek(player, target, next.startedAt)
        player.seekTo(target)
        if (prepare) player.prepare()
    }

    // Вызывается вне колбэков плеера. При игре SeekCheck ждёт продвижения
    // позиции, на паузе требуем новый кадр и READY без автоматического старта.
    fun check(player: ExoPlayer, metrics: Measurements, confirmedPosition: Long?) {
        val error = player.playerError
        val videoError = error?.type == ExoPlaybackException.TYPE_RENDERER &&
            MimeTypes.isVideo(error.rendererFormat?.sampleMimeType)
        val choices = options
        val attempt = change
        // Ошибка разбора может прийти до создания кодека и до первого кадра.
        // Новый период открывается с тем же URL, но без обработчика двух слоёв.
        val discError = error?.cause as? DiscDvException
        if ((discError != null || videoError) && disc?.fallback() == true) {
            val reason = discError?.message ?: error?.errorCodeName
            journal?.dv("Fallback", "code" to reason, "mode" to HdrMode.HDR10.name)
            switch(
                HdrChange(
                    HdrMode.HDR10,
                    selected,
                    attempt?.position ?: confirmedPosition ?: player.currentPosition,
                    SystemClock.elapsedRealtime(),
                    resetOutput = isXiaomiBox(),
                    rollback = true,
                    forceBase = true
                ),
                player,
                metrics
            )
            return
        }
        if (attempt == null && !videoError) return
        val now = SystemClock.elapsedRealtime()
        // Возвращаемся к базе один раз без перезаписи предпочтения.
        if (videoError && choices != null && choices.canRecoverBase(stream, attempt, layer != null)) {
            val fallback = HdrChange(
                choices.base,
                selected,
                attempt?.position ?: confirmedPosition ?: player.currentPosition,
                now,
                resetOutput = isXiaomiBox(),
                rollback = true,
                forceBase = stream?.dv != null
            )
            journal?.dv("Fallback", "code" to error.errorCodeName, "mode" to choices.base.name)
            switch(fallback, player, metrics)
            return
        }
        if (attempt == null) return
        if (attempt.phase == HdrPhase.RESET || attempt.phase == HdrPhase.SURFACE) {
            val next = attempt.advance(now, output.connected(surface))
            if (next !== attempt) {
                change = next
                if (next.phase == HdrPhase.PLAYBACK) applyMode(next, player, metrics)
            } else if (attempt.timedOut(now)) {
                fail(attempt, now, player, metrics)
            }
            return
        }
        val ready = !metrics.pending && player.playbackState == Player.STATE_READY
        val mode = stream?.mode
        if (error == null && mode != null && choices != null && attempt.confirmed(choices, mode, frame, ready)) {
            if (attempt.forceBase) {
                notice = fallbackNotice(mode)
                selected = HdrMode.AUTO
            } else if (attempt.rollback) {
                selected = attempt.choice
                notice = "Не удалось переключить. Восстановлен ${mode.title}"
            } else {
                save(attempt.choice)
            }
            Log.i("CinplexHdr", "#$generation playbackReady=$mode ms=${now - attempt.startedAt}")
            change = null
            return
        }

        if (attempt.phase == HdrPhase.LATE) return
        if (error != null && !videoError) {
            // Отсутствие данных MKV и ошибки сети не лечатся сменой декодера.
            change = null
            return
        }
        if (error == null && !metrics.stalled && !(ready && frame) && !attempt.timedOut(now)) return
        fail(attempt, now, player, metrics)
    }

    private fun fail(attempt: HdrChange, now: Long, player: ExoPlayer, metrics: Measurements) {
        Log.w("CinplexHdr", "#$generation failed phase=${attempt.phase} ms=${now - attempt.phaseStart}")
        journal?.event("error", "code" to "HDR_${attempt.phase}", "positionMs" to player.currentPosition)
        val rollback = attempt.retry(now)
        if (rollback != null) {
            switch(rollback, player, metrics)
        } else {
            // Снимаем блокировку пульта, но продолжаем ждать кадр только этой попытки.
            // Позднее восстановление не записывает выбор и не запускает ещё один откат.
            change = attempt.copy(phase = HdrPhase.LATE)
            notice = "Не удалось восстановить изображение. Откройте видео заново"
        }
    }
}
