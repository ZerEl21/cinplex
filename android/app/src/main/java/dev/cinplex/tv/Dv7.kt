package dev.cinplex.tv

import android.annotation.SuppressLint
import android.content.Context
import android.media.MediaCodecInfo.CodecProfileLevel
import androidx.annotation.OptIn
import androidx.core.content.edit
import androidx.media3.common.MimeTypes
import androidx.media3.common.util.UnstableApi
import androidx.media3.exoplayer.mediacodec.MediaCodecInfo
import androidx.media3.exoplayer.mediacodec.MediaCodecSelector
import androidx.media3.exoplayer.mediacodec.MediaCodecUtil

internal enum class Dv7Layer { FEL, MEL }

internal val Analysis.confirmedDv7: Dv7Layer?
    get() = if (!preliminary && !dvSeparate && codec == "HEVC" && dolbyVision && dvProfile == 7 && pq && hdr10) {
        Dv7Layer.entries.firstOrNull { it.name == dvLayer }
    } else {
        null
    }

internal data class Dv7Settings(val fel: Boolean = true, val mel: Boolean = false, val preferred: String? = null) {
    fun convert(layer: Dv7Layer) = when (layer) {
        Dv7Layer.FEL -> fel
        Dv7Layer.MEL -> mel
    }

    fun save(context: Context) {
        context.getSharedPreferences("image-v1", Context.MODE_PRIVATE).edit {
            putBoolean("felCompatibility", fel)
            putBoolean("melCompatibility", mel)
            putString("dv7Decoder", preferred)
        }
    }

    companion object {
        fun read(context: Context) = with(context.getSharedPreferences("image-v1", Context.MODE_PRIVATE)) {
            Dv7Settings(
                getBoolean("felCompatibility", true),
                getBoolean("melCompatibility", false),
                getString("dv7Decoder", null)
            )
        }
    }
}

internal const val XIAOMI_DV7 = "c2.amlogic.dolby-vision.dav1.decoder"

internal data class DvDecoder(val name: String, val profiles: Set<Int>) {
    // На API 26 сравниваем только числа из списка устройства. Компилятор
    // подставляет 256 без обращения к полю Android, добавленному в API 27.
    @get:SuppressLint("InlinedApi")
    val profile8 get() = CodecProfileLevel.DolbyVisionProfileDvheSt in profiles

    // У некоторых прошивок список пуст или неполон. У проверенной Xiaomi
    // для HEVC P7 работает именно dav1. По одному имени кодек не классифицируем.
    fun rank(xiaomi: Boolean): Int? = when {
        xiaomi && name == XIAOMI_DV7 -> 0
        CodecProfileLevel.DolbyVisionProfileDvheDtb in profiles -> 1
        profile8 -> 2
        profiles.isEmpty() -> 3
        CodecProfileLevel.DolbyVisionProfileDvheDtr in profiles ||
            CodecProfileLevel.DolbyVisionProfileDvheStn in profiles -> 4
        else -> null
    }
}

// Сохраняем системный порядок при равных условиях. Предпочтение только
// перемещает существующий вариант вперёд, остальные нужны Media3 при отказе.
internal fun dv7Order(
    decoders: List<DvDecoder>,
    xiaomi: Boolean,
    preferred: String? = null,
    supported: Set<String> = emptySet(),
    layer: Dv7Layer? = null
): List<String> = decoders.mapNotNull { decoder ->
    val rank = decoder.rank(xiaomi) ?: return@mapNotNull null
    val priority = when {
        rank == 0 -> 0
        decoder.name in supported -> 1
        else -> rank + 1
    }
    decoder to priority
}.sortedWith(
    // Некоторые декодеры P8 принимают и исходный MEL. Не меняем профиль дорожки.
    compareByDescending<Pair<DvDecoder, Int>> { it.first.name == preferred }
        .thenByDescending { layer == Dv7Layer.MEL && it.first.profile8 }
        .thenBy { it.second }
).map { it.first.name }.distinct()

@OptIn(UnstableApi::class)
internal fun MediaCodecSelector.dvHardware(): List<MediaCodecInfo> = try {
    getDecoderInfos(MimeTypes.VIDEO_DOLBY_VISION, false, false).filter {
        it.hardwareAccelerated && !it.secure && it.mimeType == MimeTypes.VIDEO_DOLBY_VISION
    }
} catch (_: MediaCodecUtil.DecoderQueryException) {
    emptyList()
}

@OptIn(UnstableApi::class)
internal fun List<MediaCodecInfo>.dvChoices() = map { info ->
    DvDecoder(info.name, info.profileLevels.map { it.profile }.toSet())
}

@OptIn(UnstableApi::class)
internal fun dv7DecoderNames() = dv7Order(MediaCodecSelector.DEFAULT.dvHardware().dvChoices(), isXiaomiBox())
