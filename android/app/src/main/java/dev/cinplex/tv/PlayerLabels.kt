package dev.cinplex.tv

import androidx.annotation.OptIn
import androidx.media3.common.C
import androidx.media3.common.Format
import androidx.media3.common.MimeTypes
import androidx.media3.common.Tracks
import androidx.media3.common.util.UnstableApi
import java.util.Locale

internal data class PlaybackHeading(
    val title: String,
    val logo: String? = null,
    val year: Int? = null,
    val season: Int? = null,
    val numbers: String? = null,
    val episode: String? = null
) {
    fun facts(duration: Long) = listOfNotNull(
        season?.let(::seasonName),
        numbers?.takeIf { it.isNotBlank() }?.let { "Серия $it" },
        episode?.takeIf { it.isNotBlank() },
        year?.toString(),
        durationLabel(duration)
    ).joinToString("  ·  ")
}

internal fun Card.playbackHeading(season: SeasonInfo? = null, episode: Episode? = null) = PlaybackHeading(
    title.name,
    logo,
    season?.year ?: title.year,
    season?.number,
    episode?.numbers,
    episode?.name
)

// Из дерева файлов карточка ещё не загружена. Сверяем вариант, в том числе у объединённых серий.
internal fun ClientApi.playbackHeading(id: Long): PlaybackHeading? {
    val variant = variant(id)
    val title = variant.titleId ?: return null
    return when (variant.category) {
        "movies" -> movie(title).takeIf { movie -> movie.variants.any { it.entry.variantId == id } }
            ?.card?.playbackHeading()
        "series" -> {
            val season = season(title, variant.season ?: return null)
            val item = season.episodes.firstOrNull { ep -> ep.variants.any { it.entry.variantId == id } } ?: return null
            series(title).card.playbackHeading(season.info, item)
        }
        else -> null
    }
}

internal data class HudOption(
    val title: String,
    val caption: String? = null,
    val selected: Boolean = false,
    val format: String? = null
)

private val russian = Locale.forLanguageTag("ru")
private val languages by lazy {
    Locale.getISOLanguages().associateBy { Locale.forLanguageTag(it).isO3Language } +
        mapOf("ger" to "de", "fre" to "fr", "chi" to "zh", "dut" to "nl", "cze" to "cs")
}

internal fun trackLanguage(tag: String?): String? {
    val code = tag?.trim()?.lowercase(Locale.ROOT)?.substringBefore('-')?.substringBefore('_')
    if (code.isNullOrEmpty() || code == "und" || code == "zxx") return null
    val locale = Locale.forLanguageTag(languages[code] ?: code)
    return locale.getDisplayLanguage(russian).takeIf { it.isNotBlank() }?.replaceFirstChar { it.titlecase(russian) }
}

private fun compactCodec(codec: String?) = when (codec) {
    "Dolby Digital", "AC3" -> "AC-3"
    "Dolby Digital+", "EAC3" -> "E-AC-3"
    "Dolby TrueHD" -> "TrueHD"
    else -> codec
}

private val channelLayout = Regex("[0-9]+[.][0-9]+")

// Карточки, плашка текущей дорожки и список выбора показывают один формат исходника.
internal fun TrackInfo.formatLabel(): String? {
    val layoutName = layout?.substringBefore('(')?.trim()
    val label = when {
        layoutName == "stereo" || layoutName == "2.0" -> "Стерео"
        layoutName == "mono" || layoutName == "1.0" -> "Моно"
        layoutName != null && channelLayout.matches(layoutName) -> layoutName
        channels == 1 -> "Моно"
        channels == 2 -> "Стерео"
        else -> channels?.let { "$it кан." }
    }
    return listOfNotNull(compactCodec(codec), label, "Atmos".takeIf { atmosConfirmed })
        .joinToString(" ").ifBlank { null }
}

internal fun trackDescription(info: TrackInfo, number: Int, selected: Boolean): HudOption {
    val language = trackLanguage(info.language) ?: "Дорожка $number"
    val format = info.formatLabel()
    val title = if (format == null) language else "$language ($format)"
    val caption = listOfNotNull(
        "Форсированные".takeIf { info.forced },
        info.title?.trim()?.takeIf { it.isNotEmpty() && !it.equals(language, ignoreCase = true) },
        info.pid?.let { "PID %04X".format(Locale.ROOT, it) },
        info.pid?.let {
            info.bitRate?.let { "${it / 1000} кбит/с" }
                ?: info.firstFrameBitRate?.let { "${it / 1000} кбит/с (первый кадр)" }
        }
    ).joinToString("  ·  ").ifBlank { null }
    return HudOption(title, caption, selected, format)
}

@OptIn(UnstableApi::class)
private fun Format.codecLabel(): String? {
    val mime = if (sampleMimeType == MimeTypes.APPLICATION_MEDIA3_CUES) codecs else sampleMimeType
    return when (mime) {
        MimeTypes.VIDEO_H264 -> "H.264"
        MimeTypes.VIDEO_H265 -> "HEVC"
        MimeTypes.VIDEO_DOLBY_VISION -> "Dolby Vision"
        MimeTypes.VIDEO_AV1 -> "AV1"
        MimeTypes.VIDEO_MPEG2 -> "MPEG-2"
        MimeTypes.AUDIO_AC3 -> "AC-3"
        MimeTypes.AUDIO_E_AC3 -> "E-AC-3"
        MimeTypes.AUDIO_E_AC3_JOC -> "E-AC-3 JOC"
        MimeTypes.AUDIO_TRUEHD -> "TrueHD"
        MimeTypes.AUDIO_DTS -> "DTS"
        MimeTypes.AUDIO_DTS_HD -> "DTS-HD"
        MimeTypes.AUDIO_AAC -> "AAC"
        MimeTypes.AUDIO_MPEG -> "MP3"
        MimeTypes.AUDIO_RAW -> "PCM"
        MimeTypes.APPLICATION_SUBRIP -> "SRT"
        MimeTypes.TEXT_SSA -> "ASS"
        MimeTypes.APPLICATION_PGS -> "PGS"
        MimeTypes.APPLICATION_VOBSUB -> "VobSub"
        MimeTypes.TEXT_VTT -> "WebVTT"
        else -> mime?.substringAfter('/')?.removePrefix("x-")?.uppercase(Locale.ROOT)
    }
}

internal data class PlayerTrack(val format: Format, val selected: Boolean, val supported: Boolean)

private fun Tracks.streams(type: Int) = groups.filter { it.type == type }.flatMap { group ->
    (0 until group.length).map {
        PlayerTrack(group.getTrackFormat(it), group.isTrackSelected(it), group.isTrackSupported(it))
    }
}

internal data class TrackMenu(val options: List<HudOption>, val emptyMessage: String) {
    val selected get() = options.firstOrNull { it.selected }
}

@OptIn(UnstableApi::class)
private fun Format.matchesTrack(track: TrackInfo): Boolean {
    val language = trackLanguage(this.language)
    val other = trackLanguage(track.language)
    val codec = compactCodec(track.codec)
    val actual = codecLabel()
    val compatible = codec == null || actual == null || codec == actual ||
        (codec.startsWith("DTS") && actual.startsWith("DTS")) ||
        (codec == "E-AC-3" && actual == "E-AC-3 JOC") ||
        (codec == "SSA" && actual == "ASS")
    return compatible && (language == null || other == null || language == other) &&
        (label.isNullOrBlank() || track.title.isNullOrBlank() || label == track.title) &&
        (channelCount <= 0 || track.channels == null || channelCount == track.channels)
}

internal fun Tracks.menu(type: Int, analysis: List<TrackInfo>?, m2ts: Boolean) =
    streams(type).menu(type, analysis, m2ts)

@OptIn(UnstableApi::class)
internal fun List<PlayerTrack>.menu(type: Int, analysis: List<TrackInfo>?, m2ts: Boolean): TrackMenu {
    val captions = type == C.TRACK_TYPE_TEXT
    // У M2TS formatId имеет вид программа/PID. Один PID может содержать
    // TrueHD и AC-3. Не подставляем формат или битрейт соседнего потока.
    val byPid = analysis?.takeIf { m2ts && it.any { track -> track.pid != null } }?.groupBy { it.pid }
    val tags = analysis?.takeIf { tracks ->
        byPid == null && tracks.size == size &&
            tracks.indices.all { i -> this[i].format.matchesTrack(tracks[i]) }
    }
    val choices = mutableListOf<HudOption>()
    forEachIndexed { i, stream ->
        if (!stream.supported) return@forEachIndexed
        val f = stream.format
        val pid = if (m2ts) streamPid(f.id) else null
        val candidates = pid?.let { byPid?.get(it) }
        val tag = candidates?.singleOrNull { f.matchesTrack(it) } ?: tags?.get(i)
        val language = tag?.language ?: f.language ?: candidates?.map { it.language }?.distinct()?.singleOrNull()
        val info = TrackInfo(
            i,
            tag?.codec ?: f.codecLabel(),
            language,
            tag?.title ?: f.label,
            if (captions) null else tag?.channels ?: f.channelCount.takeIf { it > 0 },
            false,
            captions && (tag?.forced == true || f.selectionFlags and C.SELECTION_FLAG_FORCED != 0),
            tag?.layout,
            bitRate = tag?.bitRate,
            atmosConfirmed = tag?.atmosConfirmed == true,
            pid = pid,
            firstFrameBitRate = tag?.firstFrameBitRate
        )
        choices.add(trackDescription(info, choices.size + 1, stream.selected))
    }
    if (captions && choices.isNotEmpty()) {
        choices.add(0, HudOption("Выключены", selected = choices.none { it.selected }))
    }
    val empty = when {
        isNotEmpty() -> "Нет поддерживаемых дорожек"
        captions -> "В этом видео нет субтитров"
        else -> "В этом видео нет звуковых дорожек"
    }
    return TrackMenu(choices, empty)
}

internal fun streamPid(formatId: String?): Int? =
    formatId?.substringAfterLast('/')?.toIntOrNull()?.takeIf { it in 1 until 0x1fff }

internal fun hevcProfile(codecs: String?): String? = when (codecs?.substringBefore('.')?.lowercase(Locale.ROOT)) {
    "hvc1", "hev1" -> when (codecs.substringAfter('.').substringBefore('.')) {
        "1" -> "Main"
        "2" -> "Main 10"
        else -> null
    }
    else -> null
}

internal fun Analysis.dolbyVisionBadge(): String? {
    val profile = dvProfile ?: return null
    val layer = dvLayer?.takeIf { !preliminary && profile == 7 && (it == "MEL" || it == "FEL") }
    return if (layer == null) "Dolby Vision $profile" else "Dolby Vision $profile $layer"
}

internal fun Analysis.sourceDolbyVision(): String? = dolbyVisionBadge()?.let {
    if (dvSeparate) "$it · 2 потока" else it
}

// Без подтверждённого режима рендерера подписываем только известную базу HEVC.
internal fun Analysis.hdrBadge(selectedWidth: Int?, selectedHeight: Int?): String? = when {
    dolbyVision && !dvSeparate -> null
    dvSeparate && (selectedWidth != width || selectedHeight != height || width == null || height == null) -> null
    hdr10Plus -> "HDR10+"
    hdr10 -> "HDR10"
    else -> null
}

internal fun Tracks.videoLabel(info: Analysis?, stream: HdrStream?): String {
    val video = streams(C.TRACK_TYPE_VIDEO).firstOrNull { it.selected }?.format
    val size = resolution(
        video?.width?.takeIf { it > 0 } ?: info?.width ?: 0,
        video?.height?.takeIf { it > 0 } ?: info?.height ?: 0,
        info?.interlaced == true
    )
    val hdr = stream?.badge ?: info?.takeUnless { video?.sampleMimeType == MimeTypes.VIDEO_DOLBY_VISION }
        ?.hdrBadge(video?.width, video?.height)
    val codec = info?.codec ?: video?.codecLabel()?.takeUnless { it == "Dolby Vision" }
    return listOfNotNull(size, hdr, codec, hevcProfile(video?.codecs)).distinct().joinToString(" ")
}
