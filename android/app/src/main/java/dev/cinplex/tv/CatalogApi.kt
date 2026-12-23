package dev.cinplex.tv

import com.google.gson.JsonObject
import java.net.URLEncoder

internal data class CatalogPage<T>(val items: List<T>, val more: Boolean)

internal data class CatalogTitle(
    val id: Long,
    val name: String,
    val alternate: String?,
    val year: Int?,
    val poster: String?,
    val variantCount: Int,
    val seasonCount: Int,
    val episodeCount: Int
)

internal data class Card(val title: CatalogTitle, val backdrop: String?, val logo: String?)

internal data class Choice(
    val entry: Entry,
    val directoryId: Long?,
    val edition: String?,
    val discNumber: Int?,
    val playlist: String?,
    val sizeBytes: Long?,
    val durationMs: Long?,
    val quality: String?,
    val preliminary: Boolean,
    val progress: WatchProgress?,
    val lastPlayedUtc: String? = null
)

internal data class CatalogVariant(
    val details: Details,
    val directoryId: Long?,
    val titleId: Long?,
    val category: String?,
    val season: Int?,
    val episodeId: Long?,
    val playlist: String?,
    val durationMs: Long?
)

internal data class Movie(val card: Card, val variants: List<Choice>, val extras: List<Choice>)

internal data class Series(val card: Card, val seasons: List<SeasonInfo>, val extras: List<Choice>)

internal data class SeasonInfo(
    val number: Int,
    val name: String?,
    val year: Int?,
    val poster: String?,
    val episodeCount: Int
)

internal data class EpisodeNumber(val id: Long, val number: Int)

internal data class Episode(
    val id: Long,
    val members: List<EpisodeNumber>,
    val name: String?,
    val still: String?,
    val variants: List<Choice>
)

internal data class Season(val info: SeasonInfo, val focusEpisodeId: Long, val episodes: List<Episode>)

internal data class ResumeItem(
    val kind: String,
    val name: String,
    val titleId: Long?,
    val season: Int?,
    val poster: String?,
    val variantId: Long?,
    val progress: WatchProgress?,
    val lastPlayedUtc: String
)

internal sealed interface SearchHit {
    data class Title(val id: Long, val series: Boolean, val name: String, val year: Int?, val matchedName: String?) :
        SearchHit

    data class Episode(
        val seriesId: Long,
        val seriesName: String,
        val season: Int,
        val seasonYear: Int?,
        val episode: EpisodeNumber,
        val name: String?,
        val variantId: Long?
    ) : SearchHit

    data class File(val entry: Entry, val directoryId: Long?) : SearchHit
}

private const val API = "/api/v1"

private fun JsonObject.child(key: String) = (get(key) ?: invalid()).obj()
private fun JsonObject.list(key: String) = (get(key) ?: invalid()).rows()
private fun JsonObject.count(key: String) = int(key)?.takeIf { it >= 0 } ?: invalid()

internal fun JsonObject.mediaKind() = when (text("kind")) {
    "video" -> Kind.VIDEO
    "bluray" -> Kind.BLURAY
    "clip" -> Kind.CLIP
    else -> invalid()
}

private fun JsonObject.title() = CatalogTitle(
    id("id"),
    name(),
    text("alternate"),
    int("year"),
    text("poster"),
    count("variantCount"),
    count("seasonCount"),
    count("episodeCount")
)

private fun JsonObject.card(id: Long): Card {
    val card = child("card")
    val title = card.child("title").title()
    if (title.id != id) invalid()
    return Card(title, card.text("backdrop"), card.text("logo"))
}

private fun JsonObject.choices(key: String) = list(key).map {
    Choice(
        Entry(it.id("sourceId"), it.id("entryId"), it.name(), it.mediaKind(), it.id("variantId")),
        it.number("directoryId"),
        it.text("edition"),
        it.int("discNumber"),
        it.text("playlist"),
        it.number("sizeBytes"),
        it.number("durationMs"),
        it.text("quality"),
        it.flag("preliminary"),
        it.progress(),
        it.get("progress")?.takeIf { value -> value.isJsonObject }?.asJsonObject?.text("lastPlayedUtc")
    )
}

private fun JsonObject.seasonInfo() = SeasonInfo(
    count("number"),
    text("name"),
    int("year"),
    text("poster"),
    count("episodeCount")
)

private fun <T> ClientApi.page(
    section: String,
    offset: Int,
    limit: Int,
    query: String? = null,
    parse: (JsonObject) -> T
): CatalogPage<T> {
    require(offset >= 0 && limit in 1..100)
    val search = query?.let { "&q=" + URLEncoder.encode(it, "UTF-8") }.orEmpty()
    val data = get("$API/$section?offset=$offset&limit=$limit$search").obj()
    return CatalogPage(data.list("items").map(parse), data.flag("more"))
}

internal fun ClientApi.movies(offset: Int = 0, limit: Int = 50) = page("movies", offset, limit) { it.title() }

internal fun ClientApi.shows(offset: Int = 0, limit: Int = 50) = page("series", offset, limit) { it.title() }

internal fun ClientApi.movie(id: Long): Movie {
    val data = get("$API/movies/$id").obj()
    return Movie(data.card(id), data.choices("variants"), data.choices("extras"))
}

internal fun ClientApi.series(id: Long): Series {
    val data = get("$API/series/$id").obj()
    return Series(data.card(id), data.list("seasons").map { it.seasonInfo() }, data.choices("extras"))
}

internal fun ClientApi.season(seriesId: Long, number: Int): Season {
    val data = get("$API/series/$seriesId/seasons/$number").obj()
    val info = data.child("season").seasonInfo()
    if (data.id("seriesId") != seriesId || info.number != number) invalid()
    val episodes = data.list("episodes").map { row ->
        Episode(
            row.id("id"),
            row.list("members").map { EpisodeNumber(it.id("id"), it.count("number")) },
            row.text("name"),
            row.text("still"),
            row.choices("variants")
        )
    }
    val focus = data.id("focusEpisodeId")
    if (episodes.none { it.id == focus }) invalid()
    return Season(info, focus, episodes)
}

internal fun ClientApi.resumeItems(offset: Int = 0, limit: Int = 50) = page("continue", offset, limit) {
    val kind = it.text("kind") ?: invalid()
    ResumeItem(
        kind,
        it.name(),
        if (kind == "video") null else it.id("titleId"),
        if (kind == "season") it.count("season") else null,
        it.text("poster"),
        when (kind) {
            "movie", "video" -> it.id("variantId")
            "season" -> null
            else -> invalid()
        },
        it.progress(),
        it.text("lastPlayedUtc") ?: invalid()
    )
}

internal fun ClientApi.search(query: String, offset: Int = 0, limit: Int = 50): CatalogPage<SearchHit> =
    page("search", offset, limit, query) {
        when (val kind = it.text("kind")) {
            "movie", "series" -> SearchHit.Title(
                it.id("titleId"),
                kind == "series",
                it.name(),
                it.int("year"),
                it.text("matchedName")
            )
            "episode" -> SearchHit.Episode(
                it.id("titleId"),
                it.name(),
                it.count("season"),
                it.int("seasonYear"),
                EpisodeNumber(it.id("episodeId"), it.count("number")),
                it.text("episodeName"),
                it.number("variantId")
            )
            else -> SearchHit.File(
                Entry(it.id("sourceId"), it.id("entryId"), it.name(), it.mediaKind(), it.number("variantId")),
                it.number("directoryId")
            )
        }
    }
