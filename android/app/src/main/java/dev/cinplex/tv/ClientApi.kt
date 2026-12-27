package dev.cinplex.tv

import com.google.gson.JsonElement
import com.google.gson.JsonObject
import com.google.gson.JsonParseException
import com.google.gson.JsonParser
import java.io.IOException
import java.net.URI

internal enum class Kind { FOLDER, BLURAY, VIDEO, CLIP, FEATURE }

internal data class Entry(val source: Long, val id: Long, val name: String, val kind: Kind, val variantId: Long? = null)

internal val Entry.playable get() = variantId != null && kind != Kind.FOLDER && kind != Kind.BLURAY

internal data class TrackInfo(
    val index: Int,
    val codec: String?,
    val language: String?,
    val title: String?,
    val channels: Int?,
    val default: Boolean,
    val forced: Boolean,
    val layout: String? = null,
    val bitRate: Long? = null,
    val atmosConfirmed: Boolean = false,
    val pid: Int? = null,
    val firstFrameBitRate: Long? = null
)

internal data class Analysis(
    val preliminary: Boolean,
    val durationMs: Long?,
    val codec: String?,
    val width: Int?,
    val height: Int?,
    val audio: List<TrackInfo>,
    val subtitles: List<TrackInfo>,
    val totalBitRate: Long? = null,
    val container: String? = null,
    val videoBitRate: Long? = null,
    val fps: Double? = null,
    val interlaced: Boolean = false,
    val pq: Boolean = false,
    val hdr10: Boolean = false,
    val hdr10Plus: Boolean = false,
    val dolbyVision: Boolean = false,
    val dvProfile: Int? = null,
    val dvLayer: String? = null,
    val dvSeparate: Boolean = false
)

internal data class WatchProgress(val positionMs: Long, val watched: Boolean)

internal data class Details(
    val entry: Entry,
    val sizeBytes: Long?,
    val analysis: Analysis?,
    val progress: WatchProgress? = null,
    val supportsProgress: Boolean = false,
    val feature: Entry? = null,
    val seriesId: Long? = null
)

internal data class Video(
    val name: String,
    val uri: String,
    val totalBitRate: Long? = null,
    val session: WatchSession? = null,
    val montage: Montage? = null,
    val transportStream: Boolean = name.endsWith(".m2ts", true) || name.endsWith(".mts", true),
    val variantId: Long? = null,
    val analysis: Analysis? = null,
    val seriesId: Long? = null,
    val heading: PlaybackHeading? = null
)

internal data class Montage(val version: String, val parts: List<Part>)

internal data class Part(val uri: String, val start45: Long, val duration45: Long)

internal interface VideoLibrary {
    fun list(folder: Entry?): List<Entry>
    fun details(file: Entry): Details
    fun prepare(details: Details): Video
}

internal interface ApiTransport {
    val origin: URI
    fun get(path: String): String
    fun headLocation(path: String): String?
}

internal class ClientApi(private val transport: ApiTransport) : VideoLibrary {
    private val api = "/api/v1"

    fun checkServer() {
        val server = get("$api/server").obj()
        if (server.number("apiVersion") != 1L || server.text("name").isNullOrBlank()) invalid()
    }

    override fun list(folder: Entry?): List<Entry> {
        if (folder == null) {
            checkServer()
            return get("$api/sources").rows().map {
                Entry(it.id("id"), it.id("rootId"), it.name(), Kind.FOLDER, it.number("variantId"))
            }
        }

        require(folder.kind == Kind.FOLDER || folder.kind == Kind.BLURAY)
        val main = folder.variantId?.let { folder.copy(name = "Смотреть фильм", kind = Kind.FEATURE) }
        return listOfNotNull(main) + get("$api/sources/${folder.source}/directories/${folder.id}").rows().map { row ->
            val kind = when (row.text("kind")) {
                "folder" -> Kind.FOLDER
                "bluray" -> Kind.BLURAY
                "video" -> Kind.VIDEO
                "clip" -> Kind.CLIP
                else -> invalid()
            }
            val variant = if (kind == Kind.VIDEO) row.id("variantId") else row.number("variantId")
            Entry(folder.source, row.id("id"), row.name(), kind, variant)
        }
    }

    override fun details(file: Entry): Details {
        if (file.kind == Kind.FEATURE) {
            val current = variant(file.variantId ?: invalid()).details
            if (current.entry.kind !in listOf(Kind.CLIP, Kind.BLURAY)) invalid()
            return current.copy(entry = file, feature = current.entry)
        }
        require(file.kind == Kind.VIDEO || file.kind == Kind.CLIP)
        // У варианта есть и характеристики, и связь с сериалом. Обычно хватает одного GET.
        // Для старого сервера или другого места того же файла проверяем запись в дереве.
        if (file.kind == Kind.VIDEO && file.variantId != null) {
            val current = try {
                variant(file.variantId).details
            } catch (denied: AccessDenied) {
                throw denied
            } catch (_: IOException) {
                null
            }
            if (current?.entry == file) return current
        }
        val data = get("$api/sources/${file.source}/videos/${file.id}").obj()
        return details(data, file)
    }

    fun variant(id: Long): CatalogVariant {
        val data = get("$api/variants/$id").obj()
        val file = Entry(data.id("sourceId"), data.id("id"), data.name(), data.mediaKind(), id)
        val title = data.number("titleId")
        val category = data.text("category")
        val episode = data.number("episodeId")
        val series = title?.takeIf { it > 0 && category == "series" && episode != null && episode > 0 }
        return CatalogVariant(
            details(data, file).copy(seriesId = series),
            data.number("directoryId"),
            title,
            category,
            data.int("season"),
            episode,
            data.text("playlist"),
            data.number("durationMs")
        )
    }

    private fun details(data: JsonObject, file: Entry): Details {
        // После замены на том же месте может оказаться уже другой вариант.
        if (data.id("id") != file.id || data.id("variantId") != file.variantId) invalid()
        val size = data.number("sizeBytes")?.takeIf { it >= 0 }
        if (file.kind == Kind.VIDEO && size == null) invalid()
        val info = data["analysis"]?.takeUnless { it.isJsonNull }?.obj()
        return Details(
            file,
            size,
            info?.let {
                Analysis(
                    it.flag("preliminary"),
                    it.number("durationMs"),
                    it.text("codec"),
                    it.int("width"),
                    it.int("height"),
                    it.tracks("audio"),
                    it.tracks("subtitles"),
                    it.number("totalBitRate"),
                    it.text("container"),
                    it.number("videoBitRate"),
                    it["fps"]?.takeIf { fps -> fps.isJsonPrimitive && fps.asJsonPrimitive.isNumber }?.asDouble,
                    it.optionalFlag("interlaced"),
                    it.optionalFlag("pq"),
                    it.optionalFlag("hdr10"),
                    it.optionalFlag("hdr10Plus"),
                    it.optionalFlag("dolbyVision"),
                    it.int("dvProfile"),
                    it.text("dvLayer"),
                    it.optionalFlag("dvSeparate")
                )
            },
            data.progress(),
            data.has("progress")
        )
    }

    override fun prepare(details: Details): Video = prepare(details, null)

    fun resume(variant: Long, version: String?): Video {
        val details = variant(variant).details
        if ((details.entry.kind == Kind.BLURAY) != (version == null)) invalid()
        return prepare(details, version)
    }

    private fun prepare(details: Details, version: String?): Video {
        val file = details.feature ?: details.entry
        val variant = file.variantId ?: invalid()
        val rate = details.analysis?.takeUnless { it.preliminary }?.totalBitRate
        if (file.kind == Kind.BLURAY) {
            val data = get("$api/variants/$variant/playlist").obj()
            if (data.id("variantId") != variant) invalid()
            val version = data.text("version")?.takeIf { it.matches(Regex("[A-Za-z0-9_-]+")) } ?: invalid()
            val parts = data["parts"]?.rows()?.map {
                val uri = mediaUri(it.id("clipId"), it.text("location") ?: invalid())
                val start = it.number("start45") ?: invalid()
                val duration = it.number("duration45") ?: invalid()
                if (start !in 0..0xffffffffL || duration !in 1..(0xffffffffL - start)) invalid()
                Part(uri, start, duration)
            } ?: invalid()
            if (parts.size !in 1..65535) invalid()
            return Video(
                file.name,
                parts.first().uri,
                rate,
                montage = Montage(version, parts),
                variantId = variant,
                analysis = details.analysis
            )
        }
        if (file.kind != Kind.VIDEO && file.kind != Kind.CLIP) invalid()
        val path = "/media/$variant"
        // Два HEAD без версии дадут разные защищённые адреса даже у одного файла.
        // При восстановлении сервер проверяет прежний адрес, Content-Location уже не нужен.
        val uri = if (version == null) {
            mediaUri(variant, transport.headLocation(path) ?: invalid())
        } else {
            val saved = "$path/$version"
            mediaUri(variant, saved).also { transport.headLocation(saved) }
        }
        return Video(
            file.name,
            uri,
            rate,
            variantId = variant,
            analysis = details.analysis,
            seriesId = details.seriesId
        )
    }

    private fun mediaUri(variant: Long, location: String): String {
        // Нельзя сменить сервер, вариант или принять адрес без версии.
        if (!location.matches(Regex("/media/$variant/[A-Za-z0-9_-]+"))) invalid()
        return transport.origin.resolve(location).toASCIIString()
    }

    internal fun get(path: String): JsonElement = try {
        JsonParser.parseString(transport.get(path))
    } catch (_: JsonParseException) {
        invalid()
    }

    private fun JsonObject.tracks(key: String) = (get(key) ?: invalid()).rows().map {
        TrackInfo(
            it.int("index") ?: invalid(),
            it.text("codec"),
            it.text("language"),
            it.text("title"),
            it.int("channels"),
            it.flag("default"),
            it.flag("forced"),
            it.text("layout"),
            it.number("bitRate"),
            it.optionalFlag("atmosConfirmed"),
            it.int("pid")?.takeIf { id -> id in 1 until 0x1fff },
            it.number("firstFrameBitRate")
        )
    }

    private fun JsonObject.optionalFlag(key: String) = has(key) && flag(key)
}

internal fun JsonObject.progress() = get("progress")?.takeUnless { it.isJsonNull }?.obj()?.let {
    WatchProgress(it.number("positionMs")?.takeIf { ms -> ms >= 0 } ?: invalid(), it.flag("watched"))
}

internal fun JsonElement.obj() = if (isJsonObject) asJsonObject else invalid()

internal fun JsonElement.rows() = if (isJsonArray) asJsonArray.map { it.obj() } else invalid()

internal fun JsonObject.text(key: String) = get(key)
    ?.takeIf { it.isJsonPrimitive && it.asJsonPrimitive.isString }?.asString

internal fun JsonObject.name() = text("name")?.takeIf { it.isNotBlank() } ?: invalid()

internal fun JsonObject.number(key: String) = get(key)
    ?.takeIf { it.isJsonPrimitive && it.asJsonPrimitive.isNumber }?.asString?.toLongOrNull()

internal fun JsonObject.id(key: String) = number(key)?.takeIf { it > 0 } ?: invalid()

internal fun JsonObject.int(key: String) = number(key)?.let {
    if (it in Int.MIN_VALUE..Int.MAX_VALUE) it.toInt() else invalid()
}

internal fun JsonObject.flag(key: String) = get(key)
    ?.takeIf { it.isJsonPrimitive && it.asJsonPrimitive.isBoolean }?.asBoolean ?: invalid()

internal fun invalid(): Nothing = throw IOException("Не удалось прочитать ответ Cinplex")
