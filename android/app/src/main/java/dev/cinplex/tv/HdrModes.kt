package dev.cinplex.tv

internal enum class HdrMode(val title: String) {
    AUTO("Авто"),
    DV("Dolby Vision"),
    HDR10_PLUS("HDR10+"),
    HDR10("HDR10");

    companion object {
        fun stored(value: String?) = entries.firstOrNull { it.name == value } ?: AUTO
    }
}

// Лучший режим базы HEVC. У обычной дорожки HEVC нет профиля DV.
internal fun Analysis.baseMode(
    profile: Int?,
    hdr10Display: Boolean,
    plusDisplay: Boolean,
    plusDecoder: Boolean
): HdrMode? {
    if (dvSeparate || !hdr10 || !pq || !hdr10Display || (codec != null && codec != "HEVC")) return null
    if (profile == null) {
        if (dolbyVision || dvProfile != null || !hdr10Plus) return null
    } else if (!dolbyVision || dvProfile != profile || profile !in 7..8) {
        return null
    }
    return if (hdr10Plus && plusDisplay && plusDecoder) HdrMode.HDR10_PLUS else HdrMode.HDR10
}

// Вид входного потока и ожидаемый HDR могут различаться. HDMI приложение не измеряет.
internal enum class DvPath(val badge: String, val description: String) {
    ORIGINAL(HdrMode.DV.title, "Dolby Vision · оригинал"),
    COMPATIBLE("Dolby Vision (совместимость)", "Dolby Vision 8.1 · совместимость · без EL"),
    XIAOMI_FEL("HDR10", "Dolby Vision 7 FEL · оригинал")
}

internal data class HdrStream(val mode: HdrMode, val dv: DvPath? = null, val stripPlus: Boolean = false) {
    val badge get() = dv?.badge ?: mode.title
    val description get() = dv?.description ?: if (stripPlus) {
        "HEVC · HDR10 без метаданных HDR10+"
    } else {
        "HEVC · базовый слой ${mode.title}"
    }
}

internal data class HdrOptions(val base: HdrMode, val dv: DvPath? = DvPath.ORIGINAL) {
    val modes = buildList {
        if (dv == null && base == HdrMode.HDR10) return@buildList
        add(HdrMode.AUTO)
        if (dv != null) add(HdrMode.DV)
        if (base == HdrMode.HDR10_PLUS) add(HdrMode.HDR10_PLUS)
        add(HdrMode.HDR10)
    }
    val autoLabel get() = when (dv) {
        DvPath.COMPATIBLE -> "Dolby Vision 8.1 · совместимость"
        DvPath.XIAOMI_FEL -> "Dolby Vision 7 · оригинал"
        DvPath.ORIGINAL -> HdrMode.DV.title
        null -> base.title
    }

    fun manualBase(mode: HdrMode) = mode == HdrMode.HDR10 || mode == base

    fun resolve(mode: HdrMode) = when {
        manualBase(mode) -> mode
        dv != null -> HdrMode.DV
        else -> base
    }

    // Декодер может быть одним и тем же. Учитываем и явный выбор, и откат с DV.
    fun hevcStream(choice: HdrMode, hasPlus: Boolean, plusDecoder: Boolean): HdrStream {
        val plus = base == HdrMode.HDR10_PLUS && plusDecoder && choice != HdrMode.HDR10
        if (plus) return HdrStream(HdrMode.HDR10_PLUS)
        // Если HDR10+ не поддерживается, обычное автоматическое воспроизведение
        // не требует прохода по каждому кадру. Явный HDR10 всегда исключает HDR10+.
        return HdrStream(HdrMode.HDR10, stripPlus = hasPlus && choice == HdrMode.HDR10)
    }

    fun canRecoverBase(stream: HdrStream?, attempt: HdrChange?, dv7: Boolean): Boolean = when {
        attempt?.rollback == true -> false
        // Повреждённый SEI после запуска с сохранённым HDR10. Можно вернуть исходный поток.
        stream?.stripPlus == true -> attempt == null && base == HdrMode.HDR10_PLUS
        // При ручном переходе с HDR10 на DV7 обычный откат вернёт именно HDR10, даже при наличии HDR10+.
        else -> dv7 && stream?.dv != null && attempt?.previous != HdrMode.HDR10
    }

    fun transition(choice: HdrMode, current: HdrMode?, xiaomi: Boolean): HdrTransition = when {
        resolve(choice) == current -> HdrTransition.KEEP
        xiaomi -> HdrTransition.RESET_OUTPUT
        else -> HdrTransition.RESET_DECODER
    }
}

internal enum class HdrTransition { KEEP, RESET_OUTPUT, RESET_DECODER }

internal enum class HdrPhase { RESET, SURFACE, PLAYBACK, LATE }

internal data class HdrChange(
    val choice: HdrMode,
    val previous: HdrMode,
    val position: Long,
    val startedAt: Long,
    val resetOutput: Boolean = false,
    val rollback: Boolean = false,
    val forceBase: Boolean = false,
    val phase: HdrPhase = if (resetOutput) HdrPhase.RESET else HdrPhase.PLAYBACK,
    val phaseStart: Long = startedAt
) {
    // Одинаковую миллисекунду Media3 пропускает даже при смене декодера.
    fun target(current: Long, duration: Long): Long = when {
        position != current -> position
        position > 0 -> position - 1
        duration > 1 -> 1
        else -> 0
    }

    fun retry(now: Long) = if (rollback) null else HdrChange(previous, previous, position, now, resetOutput, true)

    fun advance(now: Long, connected: Boolean): HdrChange = when {
        phase == HdrPhase.RESET && now - startedAt >= 1_500 -> copy(phase = HdrPhase.SURFACE, phaseStart = now)
        phase == HdrPhase.SURFACE && connected -> copy(phase = HdrPhase.PLAYBACK, phaseStart = now)
        else -> this
    }

    fun timedOut(now: Long) = when (phase) {
        HdrPhase.SURFACE -> now - phaseStart >= 3_000
        HdrPhase.PLAYBACK -> now - phaseStart >= 12_000
        else -> false
    }

    fun confirmed(options: HdrOptions, actual: HdrMode, frame: Boolean, ready: Boolean): Boolean =
        (phase == HdrPhase.PLAYBACK || phase == HdrPhase.LATE) && frame && ready && if (forceBase) {
            actual == options.base
        } else {
            choice in options.modes && options.resolve(choice) == actual
        }
}

// События от рендерера и PlayerView приходят независимо. Сравниваем сами объекты Surface,
// а не размеры окна или порядковые номера аппаратного декодера.
internal class HdrOutput {
    private var renderer: Any? = null
    private var decoderAt: Long? = null

    fun attached(output: Any?) {
        renderer = output
    }

    fun connected(screen: Any?) = screen != null && screen === renderer

    fun reset() {
        decoderAt = null
    }

    fun initialized(now: Long) {
        decoderAt = now
    }

    fun accepts(screen: Any?, output: Any, renderTime: Long): Boolean {
        val since = decoderAt ?: return false
        return connected(screen) && screen === output && renderTime >= since
    }
}
