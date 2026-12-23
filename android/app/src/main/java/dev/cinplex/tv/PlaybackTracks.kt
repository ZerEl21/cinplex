package dev.cinplex.tv

import android.content.Context
import android.util.Pair
import androidx.annotation.OptIn
import androidx.core.content.edit
import androidx.media3.common.C
import androidx.media3.common.util.UnstableApi
import androidx.media3.exoplayer.trackselection.DefaultTrackSelector
import androidx.media3.exoplayer.trackselection.ExoTrackSelection.Definition

internal fun Video.trackKey(binding: String?): String = when {
    binding == null -> "sample"
    seriesId != null -> "$binding.series.$seriesId"
    else -> "$binding.variant.${requireNotNull(variantId)}"
}

// Нумерация с единицы, ноль означает выключенные субтитры.
internal class TrackChoice(val type: Int, initial: Int, private val save: (Int) -> Unit) {
    @Volatile
    private var preferred = initial

    fun number(count: Int): Int {
        val wanted = preferred
        return when {
            count == 0 || (type == C.TRACK_TYPE_TEXT && wanted == 0) -> 0
            wanted in 1..count -> wanted
            else -> 1
        }
    }

    fun select(number: Int, count: Int) {
        val first = if (type == C.TRACK_TYPE_TEXT) 0 else 1
        if (count == 0 || number !in first..count || preferred == number) return
        preferred = number
        save(number)
    }
}

// Выбираем до запуска декодеров, в том числе при переходе к следующему клипу.
// Только команда с пульта меняет предпочтение. Подстановка первой дорожки временная.
@OptIn(UnstableApi::class)
internal class PlaybackTracks(context: Context, key: String) : DefaultTrackSelector(context) {
    private val preferences = context.getSharedPreferences("tracks-v1", Context.MODE_PRIVATE)
    val audio = choice(C.TRACK_TYPE_AUDIO, "$key.audio", 1)
    val subtitles = choice(C.TRACK_TYPE_TEXT, "$key.subtitles", 0)

    private fun choice(type: Int, key: String, initial: Int) =
        TrackChoice(type, preferences.getInt(key, initial)) { number ->
            preferences.edit { putInt(key, number) }
            invalidate(parameters)
        }

    override fun selectAudioTrack(
        mappedTrackInfo: MappedTrackInfo,
        rendererFormatSupports: Array<Array<IntArray>>,
        rendererMixedMimeTypeAdaptationSupports: IntArray,
        params: Parameters
    ) = select(mappedTrackInfo, audio)

    override fun selectTextTrack(
        mappedTrackInfo: MappedTrackInfo,
        rendererFormatSupports: Array<Array<IntArray>>,
        params: Parameters,
        selectedAudioLanguage: String?
    ) = select(mappedTrackInfo, subtitles)

    private fun select(info: MappedTrackInfo, choice: TrackChoice): Pair<Definition, Int>? {
        val options = mutableListOf<Pair<Definition, Int>>()
        for (renderer in 0 until info.rendererCount) {
            if (info.getRendererType(renderer) != choice.type) continue
            val groups = info.getTrackGroups(renderer)
            for (g in 0 until groups.length) {
                val group = groups[g]
                for (i in 0 until group.length) {
                    if (info.getTrackSupport(renderer, g, i) == C.FORMAT_HANDLED) {
                        options.add(Pair(Definition(group, i), renderer))
                    }
                }
            }
        }
        return options.getOrNull(choice.number(options.size) - 1)
    }
}
