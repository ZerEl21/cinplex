package dev.cinplex.tv

import com.google.gson.JsonParseException
import com.google.gson.JsonParser
import java.io.DataInputStream
import java.io.IOException
import java.io.InputStream
import java.net.Proxy
import java.net.URI
import java.nio.ByteBuffer
import java.security.SecureRandom
import java.util.Base64
import javax.net.ssl.HttpsURLConnection
import kotlin.coroutines.CoroutineContext
import kotlinx.coroutines.Dispatchers
import kotlinx.coroutines.ensureActive
import kotlinx.coroutines.suspendCancellableCoroutine
import kotlinx.coroutines.withContext

internal class Credentials(val origin: URI, val pin: ByteArray, val token: ByteArray) {
    init {
        require(pin.size == 32 && token.size == 32 && homeOrigin(origin.toString()) == origin)
    }
}

internal class Proposal(val credentials: Credentials, val code: String)

internal class AccessDenied : IOException()

internal class VideoDataPending : IOException()

private fun HttpsURLConnection.expect(status: Int) {
    if (responseCode == 401) throw AccessDenied()
    if (responseCode != status) throw IOException()
}

internal class HomeTransport(private val credentials: Credentials, private val checking: Boolean = false) :
    ApiTransport,
    WatchTransport {
    override val origin = credentials.origin
    val journal = ReportJournal()
    val progressKey = sha256(credentials.pin, credentials.token).joinToString("") { "%02x".format(it) }
    private val sockets = HomeTls(origin.host, credentials.pin).sockets()

    private fun connect(path: String, method: String): HttpsURLConnection {
        val uri = origin.resolve(path)
        if (uri.scheme != origin.scheme || uri.rawAuthority != origin.rawAuthority ||
            uri.rawPath != path.substringBefore('?') || uri.rawFragment != null ||
            uri.rawQuery != null && (method != "GET" || uri.rawPath !in lists)
        ) {
            throw IOException()
        }
        return (uri.toURL().openConnection(Proxy.NO_PROXY) as HttpsURLConnection).apply {
            sslSocketFactory = sockets
            requestMethod = method
            useCaches = false
            instanceFollowRedirects = false
            connectTimeout = if (checking) 2200 else 5000
            readTimeout = if (checking) 3000 else 15000
            setRequestProperty("Accept-Encoding", "identity")
            if (!path.startsWith("/pair/")) setRequestProperty("Authorization", "Bearer " + credentials.token.base64())
        }
    }

    internal inline fun <T> request(path: String, method: String, read: HttpsURLConnection.() -> T): T {
        val connection = connect(path, method)
        try {
            return connection.read()
        } finally {
            connection.disconnect()
        }
    }

    override fun get(path: String): String = request(path, "GET") {
        expect(200)
        inputStream.bufferedReader().use { it.readText() }
    }

    suspend fun image(path: String): ByteArray = withContext(Dispatchers.IO) {
        if (!imagePath.matches(path)) throw IOException()
        val connection = connect(path, "GET")
        try {
            suspendCancellableCoroutine { pending ->
                // Отмена приходит с главного потока. Закрытие HTTPS может
                // ждать чтения, поэтому не выполняем его в обработчике пульта.
                pending.invokeOnCancellation {
                    Dispatchers.IO.dispatch(pending.context) { connection.disconnect() }
                }
                pending.resumeWith(runCatching { connection.readImage(pending.context) })
            }
        } finally {
            connection.disconnect()
        }
    }

    private fun HttpsURLConnection.readImage(context: CoroutineContext): ByteArray {
        context.ensureActive()
        expect(200)
        val length = contentLengthLong
        if (contentType !in listOf("image/jpeg", "image/png") || contentEncoding != null ||
            length !in 1L..8 * 1024 * 1024L
        ) {
            throw IOException()
        }
        context.ensureActive()
        val result = ByteArray(length.toInt())
        inputStream.use { input ->
            var offset = 0
            while (offset < result.size) {
                context.ensureActive()
                val count = input.read(result, offset, minOf(64 * 1024, result.size - offset))
                if (count <= 0) throw IOException()
                offset += count
            }
        }
        return result
    }

    override fun headLocation(path: String): String? = request(path, "HEAD") {
        val id = journal.request()
        setRequestProperty("X-Cinplex-Request", id.toString())
        journal.event("open", "request" to id, "type" to "HEAD")
        journal.event("headers", "request" to id, "status" to responseCode)
        expect(200)
        if (getHeaderField("Accept-Ranges") != "bytes") throw IOException()
        getHeaderField("Content-Location")
    }

    override fun start(variant: Long, version: String): WatchSession =
        request("/api/v1/playback/$variant/start", "POST") {
            setRequestProperty("X-Cinplex-Version", version)
            expect(200)
            val text = inputStream.bufferedReader().use { it.readText() }
            try {
                val data = JsonParser.parseString(text).takeIf { it.isJsonObject }?.asJsonObject ?: throw IOException()
                val id = data["sessionId"]?.takeIf { it.isJsonPrimitive }?.asString ?: throw IOException()
                val position = data["positionMs"]?.takeIf { it.isJsonPrimitive }?.asString?.toLongOrNull()
                if (!SESSION_ID.matches(id) || position == null || position < 0) throw IOException()
                WatchSession(variant, id, position)
            } catch (_: JsonParseException) {
                throw IOException()
            }
        }

    override fun report(update: WatchUpdate) {
        request("/api/v1/playback/${update.variant}/progress", "PUT") {
            connectTimeout = 3000
            readTimeout = 4000
            setRequestProperty("X-Cinplex-Session", update.session)
            setRequestProperty("X-Cinplex-Sequence", update.sequence.toString())
            setRequestProperty("X-Cinplex-Position", update.positionMs.toString())
            setRequestProperty("X-Cinplex-Duration", update.durationMs.toString())
            setRequestProperty("X-Cinplex-Event", update.event)
            // Сеанс заменён или этот пакет уже принят. Повторять его бессмысленно.
            if (responseCode != 409) expect(204)
        }
    }

    private fun mediaPath(video: Video): String {
        val uri = URI(video.uri)
        val path = uri.rawPath
        if (!path.matches(Regex("/media/[1-9][0-9]*/[A-Za-z0-9_-]+")) || origin.resolve(path) != uri) {
            throw IOException()
        }
        return path
    }

    fun clipIndex(video: Video, paired: Boolean): ClipIndex? = try {
        request(mediaPath(video) + "/index", "GET") {
            connectTimeout = 1500
            readTimeout = 1500
            expect(200)
            val size = contentLengthLong
            if (contentType != "application/octet-stream" || contentEncoding != null ||
                size !in 24L..ClipIndex.MAX_BYTES.toLong()
            ) {
                throw IOException()
            }
            val bytes = ByteArray(size.toInt())
            DataInputStream(inputStream).use { it.readFully(bytes) }
            ClipIndex.decode(bytes, paired)
        }
    } catch (_: IOException) {
        // Индекс необязателен. Доступ к оригиналу проверяется на каждом Range.
        null
    }

    fun open(video: Video, start: Long, length: Long?): MediaStream {
        val path = mediaPath(video)
        if (start < 0 || length != null && (length <= 0 || length - 1 > Long.MAX_VALUE - start)) {
            throw IOException()
        }

        val connection = connect(path, "GET")
        val id = journal.request()
        val before = System.nanoTime()
        journal.event("open", "request" to id, "offset" to start, "size" to (length ?: -1))
        try {
            connection.setRequestProperty("X-Cinplex-Request", id.toString())
            val ranged = start > 0 || length != null
            val last = length?.let { start + (it - 1) }
            if (ranged) connection.setRequestProperty("Range", "bytes=$start-${last ?: ""}")
            val status = connection.responseCode
            journal.event(
                "headers",
                "request" to id,
                "status" to status,
                "elapsedMs" to (System.nanoTime() - before) / 1_000_000
            )
            if (status == 503) throw VideoDataPending()
            connection.expect(if (ranged) 206 else 200)
            val count = connection.contentLengthLong
            if (count < 1 || connection.contentEncoding != null) throw IOException()
            if (ranged) {
                val range = connection.getHeaderField("Content-Range") ?: throw IOException()
                val total = range.substringAfterLast('/').toLongOrNull() ?: throw IOException()
                val end = minOf(last ?: Long.MAX_VALUE, total - 1)
                if (total <= start || count != end - start + 1 ||
                    range != "bytes $start-$end/$total"
                ) {
                    throw IOException()
                }
            }
            return MediaStream(connection, connection.inputStream, count, id)
        } catch (e: Exception) {
            journal.event("loadError", "request" to id, "code" to e.javaClass.simpleName)
            connection.disconnect()
            throw e
        }
    }

    companion object {
        private val lists = setOf("/api/v1/movies", "/api/v1/series", "/api/v1/continue", "/api/v1/search")
        private val imagePath = Regex(
            "/api/v1/images/(?:posters/[1-9][0-9]*|" +
                "artwork/[1-9][0-9]*/(?:Poster|Backdrop|Logo|Season|Still)/-?[0-9]+/[0-9]+)/[A-F0-9]{64}"
        )

        fun pair(origin: URI): Proposal {
            require(homeOrigin(origin.toString()) == origin)
            val pin = HomeTls.discover(origin)
            val token = ByteArray(32).also { SecureRandom().nextBytes(it) }
            val credentials = Credentials(origin, pin, token)
            val client = HomeTransport(credentials)
            val hash = sha256(token)
            val nonce = client.request("/pair/begin", "POST") {
                setRequestProperty("X-Cinplex-Commit", sha256(pin, hash).base64())
                expect(200)
                if (contentLengthLong != 44L) throw IOException()
                val value = inputStream.use { it.readBytes() }
                Base64.getDecoder().decode(value).also { if (it.size != 32) throw IOException() }
            }
            client.request("/pair/finish", "POST") {
                setRequestProperty("X-Cinplex-Digest", hash.base64())
                expect(204)
            }
            val number = ByteBuffer.wrap(sha256(pin, nonce, hash)).int.toLong() and 0xffffffffL
            return Proposal(credentials, (number % 10_000L).toString().padStart(4, '0'))
        }
    }
}

internal class MediaStream(
    private val connection: HttpsURLConnection,
    val input: InputStream,
    val length: Long,
    val id: Long
) : java.io.Closeable {
    val hasClipIndex get() = connection.getHeaderField(ClipIndex.HEADER) == ClipIndex.VERSION

    override fun close() {
        try {
            input.close()
        } finally {
            connection.disconnect()
        }
    }
}
