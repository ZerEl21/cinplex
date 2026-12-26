package dev.cinplex.tv

import android.media.MediaCodecInfo.CodecCapabilities
import android.media.MediaCodecList
import android.os.Build
import androidx.annotation.OptIn
import androidx.media3.common.Format
import androidx.media3.common.MimeTypes
import androidx.media3.common.util.UnstableApi
import androidx.media3.exoplayer.mediacodec.MediaCodecInfo

// Подтипы decoder и скалярные поля понимает и сервер 1.0.0.
internal fun ReportJournal.dv(type: String, vararg fields: Pair<String, Any?>) {
    event("decoder", "type" to "dv$type", *fields)
}

@OptIn(UnstableApi::class)
internal fun ReportJournal.dvSelection(
    format: Format,
    types: IntArray,
    settings: Dv7Settings,
    mode: HdrMode,
    defaults: List<MediaCodecInfo>
) {
    dv(
        "Track",
        "codec" to format.sampleMimeType?.substringAfter('/'),
        "code" to format.codecs?.takeIf { it.matches(Regex("dv[a-z0-9]{2}\\.\\d{2}\\.\\d{2}")) },
        "width" to format.width,
        "height" to format.height,
        "mode" to mode.name,
        "output" to types.joinToString(",")
    )
    dv("Settings", "layer" to "FEL", "compatibility" to settings.fel, "decoder" to settings.preferred)
    dv("Settings", "layer" to "MEL", "compatibility" to settings.mel)
    dv("Platform", "model" to Build.MANUFACTURER, "code" to if (Build.VERSION.SDK_INT >= 31) Build.SOC_MODEL else null)
    // В отличие от Media3 Android перечисляет также псевдонимы и защищённые варианты.
    // Ошибка опроса конкретного компонента не должна прервать просмотр.
    try {
        for (codec in MediaCodecList(MediaCodecList.ALL_CODECS).codecInfos) {
            if (codec.isEncoder || MimeTypes.VIDEO_DOLBY_VISION !in codec.supportedTypes) continue
            try {
                val caps = codec.getCapabilitiesForType(MimeTypes.VIDEO_DOLBY_VISION)
                val flags = buildList {
                    if (Build.VERSION.SDK_INT >= 29) {
                        if (codec.isAlias) add("alias")
                        if (codec.isHardwareAccelerated) add("hardware")
                    }
                    if (caps.isFeatureRequired(CodecCapabilities.FEATURE_SecurePlayback)) add("secure")
                    if (caps.isFeatureRequired(CodecCapabilities.FEATURE_TunneledPlayback)) add("tunneled")
                }
                dv(
                    "Codec",
                    "decoder" to codec.name,
                    "code" to flags.joinToString(","),
                    "output" to if (Build.VERSION.SDK_INT >= 29 && codec.isAlias) codec.canonicalName else null
                )
                for (level in caps.profileLevels) {
                    dv("Profile", "decoder" to codec.name, "code" to "profile-${level.profile} level-${level.level}")
                }
            } catch (_: RuntimeException) {
                dv("Unavailable", "decoder" to codec.name)
            }
        }
    } catch (_: RuntimeException) {
        dv("Unavailable")
    }
    for (codec in defaults) dv("Media3", "decoder" to codec.name)
}
