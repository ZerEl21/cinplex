package dev.cinplex.tv

import java.io.IOException
import kotlinx.coroutines.runBlocking
import org.junit.Assert.assertEquals
import org.junit.Assert.assertThrows
import org.junit.Test

class HomeTransportTest {
    @Test
    fun acceptsOnlyPrivateIpv4AndExplicitHttps() {
        assertEquals("https://192.168.10.17:38401", homeOrigin("192.168.10.17").toString())
        assertEquals(49443, homeOrigin("https://192.168.10.17:49443").port)
        assertEquals(1234, homeOrigin("https://172.31.0.5:1234").port)
        for (text in listOf(
            "http://10.0.0.1", "10.0.0.1:0", "10.0.0.1:65536", "127.1", "0.0.0.0", "example.org",
            "172.32.0.1", "192.168.1.1#", "10.00.0.1", "10.0.0.1@outside.invalid", "10.0.0.1/path",
            "10.0.0.1:443?x", "10.0.0.1:443/", "172.16.0.256", "203.0.113.1"
        )) {
            assertThrows(IllegalArgumentException::class.java) { homeOrigin(text) }
        }
    }

    @Test
    fun rejectsNonCatalogImageAddressesBeforeConnecting() {
        val client = HomeTransport(Credentials(homeOrigin("127.0.0.1"), ByteArray(32), ByteArray(32)))
        val key = "F".repeat(64)
        val image = "/api/v1/images/posters/1/$key"
        for (path in listOf(
            "https://example.org$image",
            "//example.org$image",
            "/posters/1/$key",
            "$image?x",
            "$image#x",
            "/api/v1/images/../server",
            "/media/1/$key"
        )) {
            assertThrows(IOException::class.java) { runBlocking { client.image(path) } }
        }
    }

    @Test
    fun rejectsForeignMediaAndInvalidRangesBeforeNetwork() {
        val origin = homeOrigin("127.0.0.1")
        val client = HomeTransport(Credentials(origin, ByteArray(32), ByteArray(32)))
        for (uri in listOf(
            "http://127.0.0.1:49443/media/1/t",
            "https://127.0.0.1:1/media/1/t",
            "$origin/media/1",
            "$origin/media/1/t?x",
            "$origin/media/1/t#other",
            "$origin/other",
            "$origin/media/1/../t"
        )) {
            assertThrows(IOException::class.java) { client.open(Video("", uri), 0, null) }
        }
        val video = Video("", "$origin/media/1/token")
        assertThrows(IOException::class.java) { client.open(video, Long.MAX_VALUE, 2) }
        assertThrows(IOException::class.java) { client.open(video, -1, null) }
        assertThrows(IOException::class.java) { client.open(video, 0, 0) }
    }
}
