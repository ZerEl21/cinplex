package dev.cinplex.tv

import java.io.IOException
import java.net.HttpURLConnection
import java.net.Proxy
import java.net.URI
import java.nio.file.Files
import java.security.MessageDigest
import java.util.concurrent.TimeUnit
import javax.net.ssl.SSLException
import javax.net.ssl.SSLSocket
import kotlinx.coroutines.runBlocking
import org.junit.Assert.assertArrayEquals
import org.junit.Assert.assertEquals
import org.junit.Assert.assertNull
import org.junit.Assert.assertThrows
import org.junit.Assert.assertTrue
import org.junit.Test

class ServerContractTest {
    @Test(timeout = 90_000)
    fun pinnedHomePlayback() {
        val process = ProcessBuilder("dotnet", System.getProperty("cinplex.check"), "--tv-api")
            .redirectError(ProcessBuilder.Redirect.INHERIT)
            .start()
        try {
            val output = process.inputStream.bufferedReader()
            val (port, hash) = checkNotNull(output.readLine()).split(" ")
            val origin = homeOrigin("127.0.0.1:$port")
            val proposal = HomeTransport.pair(origin)
            assertTrue(proposal.code.matches(Regex("[0-9]{4}")))
            val keys = proposal.credentials
            val wrong = HomeTransport(Credentials(origin, ByteArray(32), keys.token))
            assertThrows(SSLException::class.java) { wrong.get("/api/v1/server") }
            // Сокет подключён к настоящему стенду, но IP, ожидаемый проверкой SAN, другой.
            val mismatched = HomeTls("127.0.0.2", keys.pin)
            (mismatched.sockets().createSocket(origin.host, origin.port) as SSLSocket).use { socket ->
                socket.soTimeout = 5000
                assertThrows(SSLException::class.java) { socket.startHandshake() }
            }
            val home = HomeTransport(keys)
            val api = ClientApi(home)
            assertThrows(AccessDenied::class.java) { api.list(null) }
            process.outputStream.bufferedWriter().use { input ->
                fun send(command: String, expected: String) {
                    input.write(command + "\n")
                    input.flush()
                    assertEquals(expected, output.readLine())
                }
                send(proposal.code, "paired")
                val source = api.list(null).single()
                val file = api.list(api.list(source).single()).single()
                val before = api.details(file)
                assertNull(before.analysis)
                assertTrue(before.supportsProgress)
                assertNull(before.progress)
                val video = api.prepare(before)
                val variant = requireNotNull(file.variantId)
                val version = video.uri.substringAfterLast('/')
                val report = Files.createTempFile("cinplex-test", ".jsonl")
                try {
                    home.journal.attach(report.toFile())
                    home.command("start")
                    home.journal.start()
                    home.journal.lastVariant = variant
                    for (probe in Probe.entries) assertTrue(home.probe(probe) >= 0)
                    home.journal.event("mark", "positionMs" to 1234)
                    home.journal.dv("Track", "code" to "dvhe.07.06", "mode" to "AUTO", "output" to "1,2")
                    home.journal.dv("Profile", "decoder" to "sample.dv", "code" to "profile-128 level-32")
                    home.journal.dv("Settings", "layer" to "MEL", "compatibility" to false)
                    home.journal.dv("Priority", "code" to "melP8", "layer" to "MEL", "decoder" to "sample.dv")
                    home.journal.dv("Order", "decoder" to "sample.dv", "selected" to 0)
                    home.journal.dv("InitError", "decoder" to "sample.dv", "code" to "CodecException")
                    home.journal.dv("Started", "decoder" to "second.dv", "output" to "ORIGINAL", "timeMs" to 1234)
                    home.journal.event("play", "type" to "command", "paused" to false, "positionMs" to 1234)
                    home.journal.event("audio", "type" to "resume", "elapsedMs" to 340)
                    home.journal.event(
                        "stall",
                        "type" to "seekReady",
                        "code" to "noAudioEvent",
                        "seek" to 1,
                        "firstMs" to 150,
                        "audioReady" to true,
                        "videoReady" to true,
                        "targetMs" to 90000,
                        "positionMs" to 91000,
                        "bufferMs" to 6000,
                        "elapsedMs" to 550
                    )
                    home.journal.event("recover", "type" to "seekReady", "seek" to 1, "targetMs" to 90000)
                    home.journal.event("audioOutput", "type" to "ac3Restart", "elapsedMs" to 110, "pending" to false)
                    home.journal.event("resumed", "type" to "recover", "seek" to 1, "elapsedMs" to 2800)
                    home.journal.event("sample", "type" to "filling", "bytes" to 12000000, "elapsedMs" to 1000)
                    home.journal.flush(true)
                    home.command("stop")
                    home.sendReport(true)
                    home.command("discard")
                    home.journal.discard()
                    home.sendReport(false)
                    assertNull(api.details(file).progress)
                } finally {
                    Files.deleteIfExists(report)
                }
                assertThrows(IOException::class.java) { home.start(variant, "wrong") }
                val session = home.start(variant, version)
                assertEquals(0L, session.positionMs)
                val point = WatchUpdate(variant, session.id, 1, 35_000, 65_000, "save")
                home.report(point)
                assertEquals(video.uri, api.resume(variant, version).uri)
                assertThrows(IOException::class.java) { api.resume(variant, "wrong") }
                home.report(point.copy(sequence = 3, positionMs = 40_000))
                home.report(point.copy(sequence = 2, event = "ended"))
                assertEquals(WatchProgress(40_000, false), api.details(file).progress)
                val unknown = api.resumeItems().items.single()
                assertEquals("video", unknown.kind)
                assertEquals(variant, unknown.variantId)
                assertEquals(api.details(file), api.variant(variant).details)
                val bytes = home.open(video, 0, null).use { it.input.readBytes() }
                assertEquals(hash, sha256(bytes).joinToString("") { "%02X".format(it) })
                for (block in ReadBlock.entries) {
                    home.open(video, 13, bytes.size - 21L).use {
                        assertArrayEquals(bytes.copyOfRange(13, bytes.size - 8), block.stream(it.input).readBytes())
                    }
                }
                assertArrayEquals(
                    bytes.takeLast(256).toByteArray(),
                    home.open(video, bytes.size - 256L, null).use { it.input.readBytes() }
                )
                send("analyze", "ready")
                assertEquals("AAC", api.details(file).analysis?.audio?.single()?.codec)
                val again = HomeTransport(Credentials(origin, keys.pin.copyOf(), keys.token.copyOf()))
                assertArrayEquals(
                    bytes.copyOfRange(10, 20),
                    again.open(video, 10, 10).use { it.input.readBytes() }
                )
                assertThrows(IOException::class.java) {
                    again.open(video.copy(uri = video.uri.replace("https:", "http:")), 0, null)
                }
                assertThrows(SSLException::class.java) { wrong.open(video, 0, null) }
                input.write("rebind\n")
                input.flush()
                val next = homeOrigin("127.0.0.1:${output.readLine().toInt()}")
                val moved = runBlocking {
                    reconnect(keys, { listOf(NearbyServer("Cinplex-1234ABCD", next)) })
                }
                assertEquals(next, moved.origin)
                val connected = HomeTransport(moved)
                assertThrows(IOException::class.java) { connected.open(video, 0, null) }
                assertThrows(IOException::class.java) { connected.start(variant, version) }
                connected.report(point.copy(sequence = 4, positionMs = 60_000))
                val resumed = ClientApi(connected).prepare(before)
                val newVersion = resumed.uri.substringAfterLast('/')
                val nextSession = connected.start(variant, newVersion)
                assertEquals(60_000L, nextSession.positionMs)
                connected.report(point.copy(sequence = 5, event = "ended"))
                assertEquals(WatchProgress(60_000, false), ClientApi(connected).details(file).progress)
                connected.report(point.copy(session = nextSession.id, positionMs = 60_000, event = "exit"))
                assertEquals(WatchProgress(0, true), ClientApi(connected).details(file).progress)
                assertEquals(0L, connected.start(variant, newVersion).positionMs)
                assertArrayEquals(
                    bytes.copyOfRange(10, 20),
                    connected.open(resumed, 10, 10).use { it.input.readBytes() }
                )
                val catalog = ClientApi(connected)
                assertTrue(catalog.resumeItems().items.isEmpty())
                send("catalog", "catalog")
                val movie = catalog.movies().items.single()
                val details = catalog.movie(movie.id)
                assertEquals(movie, details.card.title)
                val poster = checkNotNull(movie.poster)
                val bytesJpeg = runBlocking { connected.image(poster) }
                assertArrayEquals(byteArrayOf(-1, -40), bytesJpeg.copyOf(2))
                val movieEntry = details.variants.single().entry
                val fromCard = catalog.variant(checkNotNull(movieEntry.variantId))
                assertEquals(
                    details.card.playbackHeading(),
                    catalog.playbackHeading(checkNotNull(movieEntry.variantId))
                )
                assertEquals(movie.id, fromCard.titleId)
                assertNull(fromCard.details.seriesId)
                assertEquals(catalog.details(movieEntry), fromCard.details)
                val results = catalog.search("Маяк & 2019", limit = 1)
                assertTrue(results.more)
                assertEquals(movie.id, (results.items.single() as SearchHit.Title).id)
                val hit = catalog.search("Маяк & 2019", offset = 1).items.single() as SearchHit.File
                assertEquals(movieEntry, hit.entry)
                val show = catalog.shows().items.single()
                val number = catalog.series(show.id).seasons.single().number
                val season = catalog.season(show.id, number)
                assertEquals(2, season.episodes.size)
                assertEquals(season.episodes.first().id, season.focusEpisodeId)
                val episode = catalog.search("S02E02").items.first() as SearchHit.Episode
                assertEquals(season.episodes.last().id, episode.episode.id)
                val first = season.episodes.first().variants.single().entry
                val episodeId = checkNotNull(first.variantId)
                val stream = catalog.prepare(catalog.variant(episodeId).details)
                assertEquals(
                    catalog.series(show.id).card.playbackHeading(season.info, season.episodes.first()),
                    catalog.playbackHeading(episodeId)
                )
                assertEquals(show.id, stream.seriesId)
                for (row in season.episodes) {
                    val entry = row.variants.single().entry
                    val fromTree = catalog.prepare(catalog.details(entry))
                    assertEquals(entry.variantId, fromTree.variantId)
                    assertEquals(stream.trackKey(connected.progressKey), fromTree.trackKey(connected.progressKey))
                }
                val watching = connected.start(episodeId, stream.uri.substringAfterLast('/'))
                connected.report(WatchUpdate(episodeId, watching.id, 1, 65_000, 65_000, "ended"))
                val item = catalog.resumeItems().items.single()
                assertEquals("season", item.kind)
                assertEquals(show.id, item.titleId)
                assertEquals(number, item.season)
                assertEquals(episode.episode.id, catalog.season(show.id, number).focusEpisodeId)
                val destination = Destination.Show(show.id, number)
                assertEquals(destination, catalog.shelf(Shelf.CONTINUE, 0).items.single().target)
                assertEquals(number, catalog.series(show.id).visibleSeason(Destination.Show(show.id))?.number)
                val second = season.episodes.last().variants.single().entry
                val secondId = checkNotNull(second.variantId)
                val folder = Files.createTempDirectory("manual-watch").toFile()
                try {
                    val sync = WatchSync(folder, connected)
                    fun mark(id: Long, watched: Boolean) = runBlocking {
                        sync.setWatched(catalog, id, catalog.prepare(catalog.variant(id).details), watched)
                    }
                    mark(secondId, true)
                    val marked = catalog.season(show.id, number).episodes.last().variants.single()
                    assertEquals(WatchProgress(0, true), marked.progress)
                    assertEquals(marked.progress, catalog.details(second).progress)
                    assertTrue(catalog.shelf(Shelf.CONTINUE, 0).items.isEmpty())
                    mark(secondId, false)
                    assertNull(catalog.details(second).progress)
                    val reopened = catalog.season(show.id, number)
                    assertNull(reopened.episodes.last().variants.single().progress)
                    assertEquals(episode.episode.id, reopened.focusEpisodeId)
                    assertEquals(destination, catalog.shelf(Shelf.CONTINUE, 0).items.single().target)
                    mark(episodeId, false)
                    assertTrue(catalog.shelf(Shelf.CONTINUE, 0).items.isEmpty())
                    val movieId = checkNotNull(movieEntry.variantId)
                    mark(movieId, true)
                    assertEquals(WatchProgress(0, true), catalog.movie(movie.id).variants.single().progress)
                    mark(movieId, false)
                    assertNull(catalog.movie(movie.id).variants.single().progress)
                    assertNull(catalog.details(movieEntry).progress)
                    assertTrue(catalog.resumeItems().items.isEmpty())
                    assertTrue(folder.list()!!.isEmpty())
                } finally {
                    folder.deleteRecursively()
                }
                send("bluray", "bluray")
                checkDiscs(catalog, connected, source)
                send("download", "download")
                val partial = catalog.list(source).single { it.name == "Загрузка.mkv" }
                val playing = catalog.prepare(catalog.details(partial))
                val id = checkNotNull(partial.variantId)
                val watchingDownload = connected.start(id, playing.uri.substringAfterLast('/'))
                val progress = WatchUpdate(id, watchingDownload.id, 1, 30_000, 65_000, "save")
                connected.report(progress)
                assertArrayEquals(
                    bytes.copyOfRange(0, 4096),
                    connected.open(playing, 0, 4096).use { it.input.readBytes() }
                )
                assertArrayEquals(
                    bytes.takeLast(4096).toByteArray(),
                    connected.open(playing, bytes.size - 4096L, null).use { it.input.readBytes() }
                )
                val middle = bytes.size * 3 / 4
                assertThrows(VideoDataPending::class.java) { connected.open(playing, middle.toLong(), null).close() }
                send("complete", "complete")
                assertArrayEquals(
                    bytes.copyOfRange(middle, bytes.size),
                    connected.open(playing, middle.toLong(), null).use { ReadBlock.M1.stream(it.input).readBytes() }
                )
                connected.report(progress.copy(sequence = 2, positionMs = 45_000, event = "exit"))
                assertEquals(WatchProgress(45_000, false), catalog.details(partial).progress)
                send("revoke", "revoked")
                assertThrows(AccessDenied::class.java) { runBlocking { connected.image(poster) } }
                assertThrows(AccessDenied::class.java) { catalog.movies() }
                assertThrows(AccessDenied::class.java) { connected.report(point) }
                assertThrows(AccessDenied::class.java) { connected.start(variant, newVersion) }
                assertThrows(AccessDenied::class.java) { connected.open(resumed, 0, null) }
                assertThrows(AccessDenied::class.java) { ClientApi(connected).prepare(before) }
            }
            assertTrue(process.waitFor(10, TimeUnit.SECONDS))
            assertEquals(0, process.exitValue())
        } finally {
            process.outputStream.close()
            if (!process.waitFor(5, TimeUnit.SECONDS)) process.destroyForcibly()
        }
    }

    private fun checkDiscs(api: ClientApi, home: HomeTransport, source: Entry) {
        val discs = api.list(api.list(source).single { it.name == "Диски" })
        val whole = discs.single { it.name.startsWith("Полёт") }
        val entries = api.list(whole)
        val film = entries.first()
        assertEquals(Kind.FEATURE, film.kind)
        val streams = api.list(entries.single { it.name == "bdmv" }).single { it.name == "STREAM" }
        val clip = api.list(streams).single()
        val id = checkNotNull(film.variantId)
        assertEquals(id, clip.variantId)
        val file = api.prepare(api.details(clip))
        fun checkIndex(video: Video) {
            home.open(video, 0, 960).use { assertTrue(it.hasClipIndex) }
            val index = checkNotNull(home.clipIndex(video, paired = false))
            val point = checkNotNull(index.point(1_500_000, -600_000_000))
            val adapter = M2ts(point.position, 188)
            home.open(video, adapter.start, adapter.size).use {
                val raw = it.input.readBytes()
                assertEquals(192, raw.size)
                assertTrue(point.matches(raw.copyOfRange(4, 192)))
            }
        }
        checkIndex(file)
        assertNull(home.clipIndex(file, paired = true))
        assertNull(home.clipIndex(file.copy(uri = file.uri.substringBeforeLast('/') + "/wrong"), paired = false))
        val analysis = checkNotNull(file.analysis)
        assertEquals("M2TS", analysis.container)
        assertEquals("H.264", analysis.codec)
        assertEquals(320, analysis.width)
        assertEquals(2, analysis.audio.size)
        assertEquals(2, analysis.audio.mapNotNull { it.pid }.distinct().size)
        assertEquals(listOf("rus", "eng"), analysis.audio.map { it.language })
        val session = home.start(id, file.uri.substringAfterLast('/'))
        home.report(WatchUpdate(id, session.id, 1, 50_000, 1_802_000, "exit"))
        val movie = api.movies().items.single { it.name == "Полёт" }
        val choice = api.movie(movie.id).variants.single()
        assertEquals(id, choice.entry.variantId)
        val card = api.variant(id).details
        assertEquals(analysis, card.analysis)
        assertEquals(analysis, api.prepare(api.details(film)).analysis)
        assertTrue(analysis.badges(disc = choice.playlist != null).contains("Blu-ray"))
        assertEquals(WatchProgress(50_000, false), card.progress)
        assertEquals(card.progress, api.details(film).progress)
        val again = home.start(id, api.prepare(card).uri.substringAfterLast('/'))
        assertEquals(50_000, again.positionMs)
        home.report(WatchUpdate(id, again.id, 1, 1_801_000, 1_802_000, "ended"))
        assertTrue(api.details(clip).progress!!.watched)

        val montage = api.list(discs.single { it.name.startsWith("Монтаж") }).first()
        val variant = checkNotNull(montage.variantId)
        val video = api.prepare(api.details(montage))
        assertEquals(1_814_000L, video.analysis?.durationMs)
        assertEquals(analysis.audio, video.analysis?.audio)
        assertNull(video.totalBitRate)
        assertEquals(variant, video.variantId)
        val plan = checkNotNull(video.montage)
        assertEquals(listOf(0L, 40L, 20L), plan.parts.map { it.start45 / 45000 })
        assertEquals(listOf(12L, 20L, 1782L), plan.parts.map { it.duration45 / 45000 })
        assertEquals(plan.parts.first().uri, plan.parts.last().uri)
        checkIndex(video.copy(uri = plan.parts.last().uri))
        assertNull(home.clipIndex(video.copy(uri = plan.parts[1].uri), paired = false))
        for (part in plan.parts) {
            val bytes = home.open(video.copy(uri = part.uri), 0, 960).use { it.input.readBytes() }
            assertTrue(M2ts.matches(bytes))
        }
        assertThrows(IOException::class.java) { home.start(variant, video.uri.substringAfterLast('/')) }
        val watching = home.start(variant, plan.version)
        home.report(WatchUpdate(variant, watching.id, 1, 42_000, 1_814_000, "exit"))
        assertEquals(42_000, home.start(variant, plan.version).positionMs)
        assertEquals(WatchProgress(42_000, false), api.variant(variant).details.progress)
        assertEquals(variant, api.resumeItems().items.single { it.kind == "movie" }.variantId)
    }

    @Test(timeout = 90_000)
    fun browsePrepareAndSeekAcrossProbe() {
        val process = ProcessBuilder("dotnet", System.getProperty("cinplex.check"), "--client-api")
            .redirectError(ProcessBuilder.Redirect.INHERIT)
            .start()
        try {
            val output = process.inputStream.bufferedReader()
            val (port, hash) = checkNotNull(output.readLine()).split(" ")
            val server = Loopback(port.toInt())
            val api = ClientApi(server)
            val source = api.list(null).single()
            assertEquals("Образцы", source.name)
            val folder = api.list(source).single()
            assertEquals("Архив", folder.name)
            val file = api.list(folder).single()
            assertEquals("00017.mkv", file.name)
            val before = api.details(file)
            assertNull(before.analysis)
            val playback = api.prepare(before)
            val data = server.read(playback)
            assertEquals(before.sizeBytes, data.size.toLong())
            val digest = MessageDigest.getInstance("SHA-256").digest(data)
            assertEquals(hash, digest.joinToString("") { "%02X".format(it) })
            assertArrayEquals(data.takeLast(256).toByteArray(), server.read(playback, "bytes=-256"))

            process.outputStream.bufferedWriter().use { input ->
                input.write("analyze\n")
                input.flush()
                assertEquals("ready", output.readLine())
                val after = api.details(file)
                val analysis = checkNotNull(after.analysis)
                assertEquals("H.264", analysis.codec)
                assertEquals(320, analysis.width)
                assertEquals("AAC", analysis.audio.single().codec)
                assertEquals("Тест", analysis.audio.single().title)
                assertEquals("SRT", analysis.subtitles.single().codec)
                assertEquals("rus", analysis.subtitles.single().language)
                assertArrayEquals(data.copyOfRange(10, 20), server.read(playback, "bytes=10-19"))
                assertEquals(1, server.heads)
            }
            assertTrue(process.waitFor(10, TimeUnit.SECONDS))
            assertEquals(0, process.exitValue())
        } finally {
            process.outputStream.close()
            if (!process.waitFor(5, TimeUnit.SECONDS)) process.destroyForcibly()
        }
    }

    private class Loopback(port: Int) : ApiTransport {
        override val origin = URI("http://127.0.0.1:$port")
        var heads = 0

        override fun get(path: String) = request(origin.resolve(path), "GET", null).decodeToString()

        override fun headLocation(path: String): String? {
            heads++
            val connection = connect(origin.resolve(path), "HEAD")
            try {
                assertEquals(200, connection.responseCode)
                assertEquals("bytes", connection.getHeaderField("Accept-Ranges"))
                return connection.getHeaderField("Content-Location")
            } finally {
                connection.disconnect()
            }
        }

        fun read(video: Video, range: String? = null) = request(URI(video.uri), "GET", range)

        private fun request(uri: URI, method: String, range: String?): ByteArray {
            val connection = connect(uri, method)
            try {
                range?.let { connection.setRequestProperty("Range", it) }
                assertEquals(if (range == null) 200 else 206, connection.responseCode)
                return connection.inputStream.use { it.readBytes() }
            } finally {
                connection.disconnect()
            }
        }

        private fun connect(uri: URI, method: String): HttpURLConnection {
            if (uri.scheme != origin.scheme || uri.rawAuthority != origin.rawAuthority) throw IOException()
            return (uri.toURL().openConnection(Proxy.NO_PROXY) as HttpURLConnection).apply {
                requestMethod = method
                instanceFollowRedirects = false
                connectTimeout = 5_000
                readTimeout = 10_000
            }
        }
    }
}
