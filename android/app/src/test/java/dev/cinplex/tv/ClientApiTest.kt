package dev.cinplex.tv

import java.io.IOException
import java.net.URI
import org.junit.Assert.assertEquals
import org.junit.Assert.assertNull
import org.junit.Assert.assertThrows
import org.junit.Assert.assertTrue
import org.junit.Test

class ClientApiTest {
    private val source = Entry(11, 21, "Видео", Kind.FOLDER)
    private val file = Entry(11, 31, "Образец.mkv", Kind.VIDEO, 41)
    private val responses = mutableMapOf(
        "/api/v1/server" to """{"name":"Cinplex Server","apiVersion":1}""",
        "/api/v1/sources" to """[{"id":11,"name":"Видео","rootId":21}]""",
        "/api/v1/sources/11/directories/21" to """
            [
              {"id":22,"name":"Папка","kind":"folder","variantId":null},
              {"id":31,"name":"Образец.mkv","kind":"video","variantId":41}
            ]
        """,
        "/api/v1/sources/11/videos/31" to """
            {"id":31,"name":"Образец.mkv","variantId":41,"sizeBytes":180000000000,"analysis":null}
        """
    )
    private var location: String? = "/media/41/version_1-a"
    private val heads = mutableListOf<String>()
    private val client = ClientApi(
        object : ApiTransport {
            override val origin = URI("https://cinplex.invalid:1234")
            override fun get(path: String) = responses[path] ?: throw IOException("Нет маршрута $path")
            override fun headLocation(path: String): String? {
                heads += path
                return location
            }
        }
    )

    @Test
    fun navigationAndLaunchDoNotNeedAnalysis() {
        assertEquals(source, client.list(null).single())
        assertEquals(file, client.list(source).last())
        val details = client.details(file)
        assertEquals(180_000_000_000L, details.sizeBytes)
        assertNull(details.analysis)
        assertTrue(heads.isEmpty())
        val video = client.prepare(details)
        location = "/media/41/version2"
        assertEquals("https://cinplex.invalid:1234/media/41/version_1-a", video.uri)
        assertEquals(listOf("/media/41"), heads)
        assertEquals("https://cinplex.invalid:1234/media/41/version2", client.prepare(details).uri)
    }

    @Test
    fun restoreChecksTheOriginalVersionInsteadOfComparingTwoNewLocations() {
        responses["/api/v1/variants/41"] = """
            {"id":31,"sourceId":11,"kind":"video","name":"Образец.mkv","variantId":41,"sizeBytes":42}
        """
        location = null
        val video = client.resume(41, "old-version")
        assertEquals("https://cinplex.invalid:1234/media/41/old-version", video.uri)
        assertThrows(IOException::class.java) { client.resume(41, null) }
        assertThrows(IOException::class.java) { client.resume(41, "../other") }
        assertEquals(listOf("/media/41/old-version"), heads)
    }

    @Test
    fun episodeInTreeAndCatalogUsesOneSeriesAcrossSeasons() {
        fun response(id: Long, season: Int, episode: Long?) = """
            {"id":31,"sourceId":11,"kind":"video","name":"Образец.mkv","variantId":$id,
             "sizeBytes":42,"category":"series","titleId":101,"season":$season,"episodeId":$episode}
        """
        responses["/api/v1/variants/41"] = response(41, 1, 21)
        responses["/api/v1/variants/42"] = response(42, 2, 22)
        responses.remove("/api/v1/sources/11/videos/31")
        val first = client.prepare(client.details(file))
        location = "/media/42/version2"
        val second = client.prepare(client.variant(42).details)
        assertEquals(101L, first.seriesId)
        assertEquals(first.trackKey("tv"), second.trackKey("tv"))
        assertEquals(42L, second.variantId)
        location = "/media/41/version1"
        responses["/api/v1/variants/41"] = response(41, 1, null)
        assertNull(client.prepare(client.details(file)).seriesId)
    }

    @Test
    fun differentTreeEntryCannotSupplySeriesOrReplaceTheRequestedFile() {
        responses["/api/v1/variants/41"] = """
            {"id":32,"sourceId":11,"kind":"video","name":"Другой.mkv","variantId":41,
             "sizeBytes":42,"category":"series","titleId":101,"episodeId":21}
        """
        val details = client.details(file)
        assertEquals(file, details.entry)
        assertEquals(180_000_000_000L, details.sizeBytes)
        assertNull(details.seriesId)
        responses.remove("/api/v1/sources/11/videos/31")
        assertThrows(IOException::class.java) { client.details(file) }
    }

    @Test
    fun discKeepsSeparateDvInSourceAndUsesHdr10InPlayer() {
        responses["/api/v1/variants/41"] = """
            {"id":31,"sourceId":11,"kind":"bluray","name":"Орбита","variantId":41,"playlist":"00001",
             "analysis":{"preliminary":false,"container":"M2TS","totalBitRate":66000000,"codec":"HEVC",
                "width":3840,"height":2160,"pq":true,"hdr10":true,"dolbyVision":true,
                "dvProfile":7,"dvLayer":"MEL","dvSeparate":true,
                "audio":[{"index":2,"codec":"Dolby TrueHD","channels":8,"layout":"7.1","default":false,"forced":false,
                          "pid":4352,"firstFrameBitRate":7200000,"language":"eng"}],
                "subtitles":[{"index":3,"codec":"PGS","default":false,"forced":false}]}}
        """
        responses["/api/v1/variants/41/playlist"] = """
            {"variantId":41,"version":"v1","parts":[
              {"clipId":42,"location":"/media/42/abc","start45":1,"duration45":45000}
            ]}
        """
        val video = client.prepare(client.details(file.copy(kind = Kind.FEATURE)))
        val info = requireNotNull(video.analysis)
        assertEquals(0x1100, info.audio.single().pid)
        assertEquals(7200000L, info.audio.single().firstFrameBitRate)
        assertNull(info.subtitles.single().pid)
        assertEquals(66_000_000L, video.totalBitRate)
        assertEquals(
            listOf("Blu-ray", "4K", "HEVC", "Dolby Vision 7 MEL", "HDR10", "TrueHD 7.1", "PGS"),
            info.badges(disc = true)
        )
        assertEquals("Dolby Vision 7 MEL · 2 потока", info.sourceDolbyVision())
        assertEquals("HDR10", info.hdrBadge(3840, 2160))
        assertNull(info.hdrBadge(1920, 1080))
        assertNull(info.hdrBadge(null, null))
        assertNull(info.confirmedDv7)
        assertNull(info.baseMode(7, true, true, true))
        assertNull(info.copy(dvSeparate = false).hdrBadge(3840, 2160))
        assertEquals(Dv7Layer.MEL, info.copy(dvSeparate = false).confirmedDv7)
        location = "/media/41/version1"
        assertEquals(info, client.prepare(Details(file.copy(kind = Kind.CLIP), 42L, info)).analysis)
    }

    @Test
    fun playlistRequiresVersionedClipsFromTheSameServerAndValidTimes() {
        val details = Details(file.copy(kind = Kind.BLURAY), null, null)
        val path = "/api/v1/variants/41/playlist"
        val valid = """
            {"variantId":41,"version":"v1","parts":[
              {"clipId":42,"location":"/media/42/abc","start45":1,"duration45":45000}
            ]}
        """
        responses[path] = valid
        assertEquals(1L, client.prepare(details).montage!!.parts.single().start45)
        for (bad in listOf(
            valid.replace("/media/42", "https://other.invalid/media/42"),
            valid.replace("/media/42", "/media/43"),
            valid.replace("/abc", "/../file"),
            valid.replace("45000", "0"),
            valid.replace("45000", "4294967295"),
            valid.replace("41", "40")
        )) {
            responses[path] = bad
            assertThrows(IOException::class.java) { client.prepare(details) }
        }
    }

    @Test
    fun usesTotalBitRateOnlyFromFinalAnalysis() {
        val path = "/api/v1/sources/11/videos/31"
        assertNull(client.prepare(client.details(file)).totalBitRate)
        for (preview in listOf(false, true)) {
            responses[path] = """
                {"id":31,"name":"Образец.mkv","variantId":41,"sizeBytes":180000000000,
                  "analysis":{"preliminary":$preview,"totalBitRate":96000000,"videoBitRate":63000000,
                    "audio":[],"subtitles":[]}}
            """
            assertEquals(if (preview) null else 96_000_000L, client.prepare(client.details(file)).totalBitRate)
        }
    }

    @Test
    fun keepsVariantAndHdrDataForPlaybackEvenDuringDownload() {
        val path = "/api/v1/sources/11/videos/31"
        for (preview in listOf(false, true)) {
            responses[path] = """
                {"id":31,"name":"Образец.mkv","variantId":41,"sizeBytes":180000000000,
                  "analysis":{"preliminary":$preview,"pq":true,"hdr10":true,"dolbyVision":true,
                    "dvProfile":7,"audio":[],"subtitles":[]}}
            """
            val video = client.prepare(client.details(file))
            assertEquals(41L, video.variantId)
            assertEquals("Dolby Vision 7", video.analysis?.sourceDolbyVision())
            assertEquals(HdrMode.HDR10, video.analysis?.baseMode(7, true, false, false))
        }
    }

    @Test
    fun showsOnlyKnownSourceLayersForFinalProfileSeven() {
        val path = "/api/v1/sources/11/videos/31"
        for (layer in listOf("FEL", "MEL", "unknown")) {
            responses[path] = """
                {"id":31,"name":"Образец.mkv","variantId":41,"sizeBytes":180000000000,
                  "analysis":{"preliminary":false,"pq":true,"hdr10":true,"dolbyVision":true,
                    "dvProfile":7,"dvLayer":"$layer","audio":[],"subtitles":[]}}
            """
            val info = requireNotNull(client.prepare(client.details(file)).analysis)
            val expected = if (layer == "unknown") "Dolby Vision 7" else "Dolby Vision 7 $layer"
            assertEquals(expected, info.sourceDolbyVision())
            assertEquals(listOf(expected, "HDR10"), info.badges())
            assertEquals(
                listOf("Предварительно", "Dolby Vision 7", "HDR10"),
                info.copy(preliminary = true).badges()
            )
            assertEquals("Dolby Vision 7", info.copy(preliminary = true).sourceDolbyVision())
            assertEquals("Dolby Vision 8", info.copy(dvProfile = 8).sourceDolbyVision())
            assertEquals(HdrMode.HDR10, info.baseMode(7, true, false, false))
        }
    }

    @Test
    fun rejectsMissingForeignUnversionedOrRewrittenLocations() {
        val details = client.details(file)
        for (invalid in listOf(
            null, "/media/41", "/media/41/", "/media/42/other", "/media/41/../admin",
            "//host.invalid/media/41/data", "https://host.invalid/media/41/data",
            "/media/41/a?b", "/media/41/%2F", "/media/41/v#fragment"
        )) {
            location = invalid
            assertThrows(IOException::class.java) { client.prepare(details) }
        }
    }

    @Test
    fun staleEntryAndUnexpectedResponseCannotSelectAnotherVariant() {
        assertThrows(IOException::class.java) { client.details(file.copy(variantId = 99)) }
        for (bad in listOf("{}", "<html>", """{"id":31,"variantId":41.9}""")) {
            responses["/api/v1/sources/11/videos/31"] = bad
            assertThrows(IOException::class.java) { client.details(file) }
        }
        assertTrue(heads.isEmpty())
    }

    @Test
    fun incompatibleServerIsRejectedBeforeListing() {
        responses["/api/v1/server"] = """{"name":"Cinplex Server","apiVersion":2}"""
        responses.remove("/api/v1/sources")
        assertThrows(IOException::class.java) { client.list(null) }
    }

    @Test
    fun distinguishesEmptyTracksFromUnknownAndKeepsLongIds() {
        responses["/api/v1/sources/11/videos/31"] = """
            {"id":31,"name":"Образец.mkv","variantId":9007199254740993,"sizeBytes":42,
              "analysis":{"preliminary":true,"durationMs":12345,"audio":[],"subtitles":[
                {"index":8,"codec":"SRT","language":"rus","default":false,"forced":true}
              ]}}
        """
        val info = client.details(file.copy(variantId = 9_007_199_254_740_993L)).analysis!!
        assertTrue(info.preliminary)
        assertEquals(12345L, info.durationMs)
        assertTrue(info.audio.isEmpty())
        assertTrue(info.subtitles.single().forced)
    }
}
