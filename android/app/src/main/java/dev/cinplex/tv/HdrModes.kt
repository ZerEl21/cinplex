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

// У одной дорожки два способа декодирования. HEVC отдаёт и статические,
// и встроенные динамические метаданные. Раздельного выключателя HDR10+ нет.
internal fun Analysis.baseMode(
    profile: Int,
    hdr10Display: Boolean,
    plusDisplay: Boolean,
    plusDecoder: Boolean
): HdrMode? {
    if (!dolbyVision || dvProfile != profile || profile !in 7..8 || !hdr10 || !pq || !hdr10Display) return null
    if (!hdr10Plus || !plusDisplay) return HdrMode.HDR10
    return if (plusDecoder) HdrMode.HDR10_PLUS else null
}

internal val Analysis.confirmedFel: Boolean
    get() = !preliminary && codec == "HEVC" && dolbyVision && dvProfile == 7 && dvLayer == "FEL" && pq && hdr10

// Вид входного потока и ожидаемый HDR могут различаться. HDMI приложение не измеряет.
internal enum class DvPath(val badge: String, val description: String) {
    ORIGINAL(HdrMode.DV.title, "Dolby Vision · оригинал"),
    COMPATIBLE("Dolby Vision (совместимость)", "Dolby Vision 8.1 · совместимость · без EL"),
    XIAOMI_FEL("HDR10", "Dolby Vision 7 FEL · оригинал")
}

internal data class HdrStream(val mode: HdrMode, val dv: DvPath? = null) {
    val badge get() = dv?.badge ?: mode.title
    val description get() = dv?.description ?: "HEVC · базовый слой ${mode.title}"
}

internal data class HdrOptions(val base: HdrMode, val dv: DvPath? = DvPath.ORIGINAL) {
    val modes = if (dv == null) emptyList() else listOf(HdrMode.AUTO, HdrMode.DV, base)
    val autoLabel get() = when (dv) {
        DvPath.COMPATIBLE -> "Dolby Vision 8.1 · совместимость"
        DvPath.XIAOMI_FEL -> "Dolby Vision 7 · оригинал"
        DvPath.ORIGINAL -> HdrMode.DV.title
        null -> base.title
    }

    fun resolve(mode: HdrMode) = if (mode == base || dv == null) base else HdrMode.DV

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
    val failedConversion: Boolean = false,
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
        (phase == HdrPhase.PLAYBACK || phase == HdrPhase.LATE) && frame && ready && if (failedConversion) {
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
