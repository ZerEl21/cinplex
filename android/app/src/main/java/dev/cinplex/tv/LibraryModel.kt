package dev.cinplex.tv

internal enum class Shelf(val heading: String) {
    CONTINUE("Продолжить просмотр"),
    FILMS("Фильмы"),
    SHOWS("Сериалы"),
    MENU("Меню")
}

internal sealed interface Destination : java.io.Serializable {
    data class Film(val id: Long, val variant: Long?) : Destination
    data class Show(val id: Long, val season: Int? = null) : Destination
    data class File(val variant: Long) : Destination
    data object Videos : Destination
    data object Settings : Destination
}

internal data class Tile(
    val target: Destination,
    val name: String,
    val poster: String? = null,
    val year: Int? = null,
    val seasons: Int = 0,
    val progress: WatchProgress? = null
)

internal fun ClientApi.shelf(shelf: Shelf, offset: Int): CatalogPage<Tile> {
    fun <T> CatalogPage<T>.tiles(map: (T) -> Tile) = CatalogPage(items.map(map), more)
    return when (shelf) {
        Shelf.CONTINUE -> resumeItems(offset).tiles {
            val target = when (it.kind) {
                "movie" -> Destination.Film(it.titleId ?: invalid(), it.variantId)
                "season" -> Destination.Show(it.titleId ?: invalid(), it.season ?: invalid())
                else -> Destination.File(it.variantId ?: invalid())
            }
            val name = if (target is Destination.File) fileHeading(it.name) else it.name
            Tile(target, name, it.poster, progress = it.progress)
        }
        Shelf.FILMS -> movies(offset).tiles { Tile(Destination.Film(it.id, null), it.name, it.poster, it.year) }
        Shelf.SHOWS -> shows(offset).tiles {
            Tile(Destination.Show(it.id), it.name, it.poster, it.year, it.seasonCount)
        }
        Shelf.MENU -> CatalogPage(
            listOf(Tile(Destination.Videos, "Каталог видео"), Tile(Destination.Settings, "Настройки")),
            false
        )
    }
}

// Только подпись неизвестного видео. Оставляем десятичные точки (5.1, 7.1),
// а разделители слов превращаем в места для переноса. В дереве имя исходное.
private val separators = Regex("""_+|(?<!\d)\.|\.(?!\d)""")

internal fun fileHeading(name: String): String =
    name.substringBeforeLast('.').replace(separators, " ").trim().ifBlank { name }

internal fun List<Choice>.preferred(variant: Long? = null): Choice? =
    firstOrNull { it.entry.variantId == variant } ?: maxByOrNull { it.lastPlayedUtc.orEmpty() }

internal fun Series.visibleSeason(request: Destination.Show) = if (request.season == null) {
    seasons.singleOrNull()
} else {
    seasons.firstOrNull { it.number == request.season }
}

internal fun Season.focusIndex(previous: Long?) = episodes.indexOfFirst { it.id == previous }.takeIf { it >= 0 }
    ?: episodes.indexOfFirst { it.id == focusEpisodeId }.coerceAtLeast(0)

internal fun List<Tile>.focusIndex(previous: Destination?) = indexOfFirst { it.target == previous }.coerceAtLeast(0)

internal fun durationLabel(ms: Long?): String? {
    if (ms == null || ms <= 0) return null
    val minutes = ms / 60_000
    return when {
        minutes == 0L -> "меньше минуты"
        minutes < 60 -> "$minutes мин"
        minutes % 60 == 0L -> "${minutes / 60} ч"
        else -> "${minutes / 60} ч ${minutes % 60} мин"
    }
}

private fun countLabel(n: Int, one: String, few: String, many: String): String {
    val word = when {
        n % 100 in 11..14 -> many
        n % 10 == 1 -> one
        n % 10 in 2..4 -> few
        else -> many
    }
    return "$n $word"
}

internal fun episodes(n: Int) = countLabel(n, "серия", "серии", "серий")

internal fun seasons(n: Int) = countLabel(n, "сезон", "сезона", "сезонов")

internal fun seasonName(number: Int) = if (number == 0) "Спецвыпуски" else "Сезон $number"

internal val Episode.numbers get() = members.joinToString(", ") { it.number.toString() }

internal fun resolution(w: Int, h: Int, interlaced: Boolean) = when {
    w >= 7680 || h >= 4320 -> "8K"
    w >= 3840 || h >= 2160 -> "4K"
    w >= 1920 || h >= 1080 -> if (interlaced) "1080i" else "1080p"
    w >= 1280 || h >= 720 -> "720p"
    h > 0 -> "$h" + if (interlaced) "i" else "p"
    else -> null
}

internal fun Analysis.badges(disc: Boolean = false): List<String> = buildList {
    if (disc) add("Blu-ray")
    if (preliminary) add("Предварительно")
    resolution(width ?: 0, height ?: 0, interlaced)?.let { add(it) }
    codec?.let { add(it) }
    if (dolbyVision) add(dolbyVisionBadge() ?: "Dolby Vision")
    if (hdr10Plus) {
        add("HDR10+")
    } else if (hdr10) {
        add("HDR10")
    }
    addAll(audio.mapNotNull { it.formatLabel() }.distinct())
    if (disc) addAll(subtitles.mapNotNull { it.codec }.distinct())
}

internal fun Choice.label() = listOfNotNull(edition, quality, playlist, entry.name).joinToString("   ·   ")

// Плашки переносим целиком. Если нижняя строка тоже занята, оставляем
// место для точного числа оставшихся форматов, включая вытесненные.
internal fun badgeRows(
    labels: List<String>,
    width: Int,
    gap: Int,
    maxRows: Int,
    measure: (String) -> Int
): List<List<String>> {
    val rows = mutableListOf<MutableList<String>>()
    var used = 0
    for ((index, label) in labels.withIndex()) {
        val size = measure(label)
        if (rows.isEmpty() || used + gap + size > width) {
            if (rows.size == maxRows) {
                var hidden = labels.size - index
                val last = rows.last()
                while (last.isNotEmpty() && used + gap + measure("+$hidden") > width) {
                    used -= measure(last.removeAt(last.lastIndex)) + gap
                    hidden++
                }
                last.add("+$hidden")
                break
            }
            rows.add(mutableListOf())
            used = 0
        }
        if (rows.last().isNotEmpty()) used += gap
        rows.last().add(label)
        used += size
    }
    return rows
}
