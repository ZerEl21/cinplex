package dev.cinplex.tv

import com.google.gson.JsonParser
import java.io.ByteArrayOutputStream
import java.io.File
import java.io.IOException
import java.io.OutputStream
import java.net.HttpURLConnection
import java.net.URL
import java.security.MessageDigest
import kotlinx.coroutines.currentCoroutineContext
import kotlinx.coroutines.ensureActive

private const val REPOSITORY = "ZerEl21/cinplex"
internal const val UPDATE_DAY = 86_400_000L
internal const val APK_LIMIT = 256L * 1024 * 1024

internal fun updateDue(firstRun: Long, lastCheck: Long, now: Long) =
    now - firstRun >= UPDATE_DAY && now - lastCheck >= UPDATE_DAY

private fun versionParts(version: String): List<Int> {
    require(version.matches(Regex("""(0|[1-9][0-9]{0,4})(\.(0|[1-9][0-9]{0,4})){2}""")))
    return version.split('.').map { it.toInt() }
}

private fun compareVersions(left: String, right: String) =
    versionParts(left).zip(versionParts(right)) { a, b -> a - b }.firstOrNull { it != 0 } ?: 0

internal data class TvRelease(val version: String, val size: Long, val sha256: String, private val tag: String) {
    val url get() = "https://github.com/$REPOSITORY/releases/download/$tag/Cinplex-TV-$version.apk"

    fun accepts(packageId: String, versionName: String?, versionCode: Long, sameSigner: Boolean) =
        packageId == BuildConfig.APPLICATION_ID && versionName == version &&
            versionCode > BuildConfig.VERSION_CODE && sameSigner

    companion object {
        fun parse(json: String, current: String): TvRelease? {
            val release = JsonParser.parseString(json).asJsonObject
            require(release.get("draft").toString() == "false" && release.get("prerelease").toString() == "false")
            val tag = release.get("tag_name").asString
            require(tag.startsWith("v"))
            val releaseVersion = tag.drop(1)
            if (compareVersions(releaseVersion, current) <= 0) return null
            // В выпуске только сервера тот же APK доступен по новому тегу.
            val asset = release.getAsJsonArray("assets").single {
                val name = it.asJsonObject.get("name").asString
                name.startsWith("Cinplex-TV-") && name.endsWith(".apk")
            }.asJsonObject
            val version = asset.get("name").asString.removePrefix("Cinplex-TV-").removeSuffix(".apk")
            require(compareVersions(version, releaseVersion) <= 0)
            if (compareVersions(version, current) <= 0) return null
            val size = asset.get("size").asLong
            val digest = asset.get("digest").asString
            require(size in 1..APK_LIMIT && digest.matches(Regex("sha256:[a-f0-9]{64}")))
            return TvRelease(version, size, digest.removePrefix("sha256:"), tag)
        }

        suspend fun latest(): TvRelease? {
            val bytes = ByteArrayOutputStream()
            download("https://api.github.com/repos/$REPOSITORY/releases/latest", bytes, 1024 * 1024)
            return parse(bytes.toString("UTF-8"), BuildConfig.VERSION_NAME)
        }
    }

    suspend fun fetch(target: File) {
        val hash = target.outputStream().use { download(url, it, size) }
        if (target.length() != size || hash != sha256) throw IOException()
    }
}

// Отдельный запрос без ключа домашнего сервера.
// GitHub перенаправляет загрузку вложений на собственный CDN.
private suspend fun download(url: String, output: OutputStream, limit: Long): String {
    val job = currentCoroutineContext()
    val start = System.nanoTime()
    var next = URL(url)
    repeat(5) {
        job.ensureActive()
        require(next.protocol == "https" && next.userInfo == null && next.port in listOf(-1, 443))
        val hosts = setOf("api.github.com", "github.com", "release-assets.githubusercontent.com")
        require(next.host in hosts || next.host == "objects.githubusercontent.com")
        val connection = next.openConnection() as HttpURLConnection
        try {
            connection.instanceFollowRedirects = false
            connection.connectTimeout = 10_000
            connection.readTimeout = 15_000
            connection.useCaches = false
            connection.setRequestProperty("User-Agent", "Cinplex-TV/${BuildConfig.VERSION_NAME}")
            if (connection.responseCode in listOf(301, 302, 303, 307, 308)) {
                next = URL(next, connection.getHeaderField("Location") ?: throw IOException())
                return@repeat
            }
            if (connection.responseCode != 200 || connection.contentLengthLong > limit) throw IOException()
            val hash = MessageDigest.getInstance("SHA-256")
            connection.inputStream.use { input ->
                val buffer = ByteArray(64 * 1024)
                var total = 0L
                while (true) {
                    job.ensureActive()
                    if (System.nanoTime() - start > 600_000_000_000L) throw IOException()
                    val count = input.read(buffer)
                    if (count < 0) break
                    total += count
                    if (total > limit) throw IOException()
                    hash.update(buffer, 0, count)
                    output.write(buffer, 0, count)
                }
            }
            return hash.digest().joinToString("") { "%02x".format(it) }
        } finally {
            connection.disconnect()
        }
    }
    throw IOException()
}
