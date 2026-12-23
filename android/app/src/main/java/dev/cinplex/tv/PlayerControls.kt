package dev.cinplex.tv

import androidx.compose.runtime.getValue
import androidx.compose.runtime.mutableStateOf
import androidx.compose.runtime.setValue

internal enum class HudButton(val title: String) {
    SUBTITLES("Субтитры"),
    AUDIO("Озвучка"),
    HDR("Изображение"),
    INFO("Техническая информация")
}

// Весь экран принимает клавиши в одном месте, включая отпускание после смены фокуса.
internal class PlayerControls(paused: Boolean = false) {
    var visible by mutableStateOf(paused)
        private set
    var timeline by mutableStateOf(false)
        private set
    var button by mutableStateOf<HudButton?>(null)
        private set
    var row by mutableStateOf<Int?>(null)
        private set
    var resumed by mutableStateOf(false)
        private set
    val menu get() = button.takeIf { row != null }
    val canSeek get() = button == null

    fun toggle(playWhenReady: Boolean): Boolean {
        // ОК на шкале продолжает просмотр. После продолжения повторный ОК сразу ставит на паузу.
        val play = !playWhenReady || (visible && !resumed && button == null)
        hide()
        visible = true
        resumed = play
        return play
    }

    fun move(dx: Int, dy: Int, buttons: List<HudButton>, rows: Int) {
        resumed = false
        val index = row
        val current = button
        when {
            !visible && dy != 0 -> visible = true
            index != null -> row = (index + dy).coerceIn(0, (rows - 1).coerceAtLeast(0))
            dy != 0 -> {
                timeline = dy > 0
                button = if (timeline) null else current ?: HudButton.AUDIO
            }
            current != null -> button = buttons[(buttons.indexOf(current) + dx).coerceIn(buttons.indices)]
        }
    }

    fun open(selected: Int) {
        if (button != null) row = selected.coerceAtLeast(0)
    }

    fun closeMenu() {
        row = null
    }

    fun hide() {
        closeMenu()
        visible = false
        timeline = false
        button = null
        resumed = false
    }

    fun timeout(playing: Boolean): Long? = when {
        !visible || !playing || row != null -> null
        resumed -> 2_000L
        else -> 5_000L
    }
}

internal data class SeekHint(
    val origin: Long,
    val target: Long,
    val forward: Boolean,
    val pressTime: Long,
    val released: Boolean = false
) {
    val delta: String
        get() {
            val seconds = kotlin.math.abs(target - origin) / 1_000
            val sign = if (forward) "+" else "−"
            return "$sign${seconds / 60}:" + (seconds % 60).toString().padStart(2, '0')
        }
}

internal fun hudTime(ms: Long): String {
    if (ms < 0) return "—"
    val seconds = ms / 1_000
    val hours = seconds / 3600
    val minutes = (seconds / 60 % 60).toString()
    val prefix = if (hours > 0) "$hours:" + minutes.padStart(2, '0') else minutes
    return prefix + ":" + (seconds % 60).toString().padStart(2, '0')
}
