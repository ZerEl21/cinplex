package dev.cinplex.tv

import java.io.IOException
import java.net.Inet4Address
import java.net.InetAddress
import javax.net.ssl.SSLException
import kotlinx.coroutines.channels.Channel
import kotlinx.coroutines.delay
import kotlinx.coroutines.runBlocking
import kotlinx.coroutines.withTimeout
import org.junit.Assert.assertEquals
import org.junit.Assert.assertFalse
import org.junit.Assert.assertNull
import org.junit.Assert.assertSame
import org.junit.Assert.assertThrows
import org.junit.Assert.assertTrue
import org.junit.Test

class ServerSearchTest {
    private val saved = Credentials(homeOrigin("192.168.10.17"), ByteArray(32) { 1 }, ByteArray(32) { 2 })
    private val name = "Cinplex-CAFE1234"
    private val next = NearbyServer(name, homeOrigin("192.168.10.29"))

    @Test
    fun immediateAndTimedRetryDuringSlowDiscovery() = runBlocking {
        assertEquals(5000L, RETRY_INTERVAL_MS)
        for (manual in listOf(true, false)) {
            val retry = Channel<Unit>(Channel.CONFLATED)
            var attempts = 0
            var discoveries = 0
            val connected = withTimeout(2000L) {
                awaitServer(
                    saved,
                    search = {
                        discoveries++
                        if (manual) retry.trySend(Unit)
                        delay(6000)
                        emptyList()
                    },
                    retry = retry,
                    waiting = {},
                    interval = if (manual) RETRY_INTERVAL_MS else 25L
                ) {
                    if (++attempts == 1) throw IOException()
                }
            }
            assertSame(saved, connected)
            assertEquals(2, attempts)
            assertEquals(1, discoveries)
        }
    }

    @Test
    fun waitingAcceptsVerifiedMoveAndStopsOnRevocation() {
        for (denied in listOf(false, true)) {
            fun connect() = runBlocking {
                withTimeout(2000L) {
                    awaitServer(saved, { listOf(next) }, Channel(), {}) {
                        if (it === saved) throw IOException()
                        assertSame(it.pin, saved.pin)
                        assertSame(it.token, saved.token)
                        if (denied) throw AccessDenied()
                    }
                }
            }
            if (denied) {
                assertThrows(AccessDenied::class.java) { connect() }
            } else {
                assertEquals(next.origin, connect().origin)
            }
        }
    }

    @Test
    fun acceptsOnlyCinplexOnPrivateIpv4AndNonPrivilegedPort() {
        assertTrue(validService("_cinplex._tcp.", name))
        assertTrue(validService("._cinplex._tcp.local.", name))
        assertFalse(validService("_http._tcp.", name))
        assertFalse(validService("_cinplex._tcp.", "Другой"))
        val local = InetAddress.getByName("192.168.10.29") as Inet4Address
        assertEquals(next, discovered(name, local, 38401))
        for (port in listOf(1024, 38403, 49443, 54001, 65535)) {
            assertEquals(port, discovered(name, local, port)?.origin?.port)
        }
        for (port in listOf(-1, 0, 80, 443, 1023, 65536)) assertNull(discovered(name, local, port))
        assertNull(discovered("Other", local, 54001))
        assertNull(discovered(name, InetAddress.getByName("127.0.0.1") as Inet4Address, 49443))
        assertNull(discovered(name, InetAddress.getByName("203.0.113.1") as Inet4Address, 49443))
    }

    @Test
    fun portCanMoveAloneOrTogetherWithIpWithoutChangingTheBinding() {
        for (host in listOf(saved.origin.host, "192.168.10.29")) {
            val server = checkNotNull(discovered(name, InetAddress.getByName(host) as Inet4Address, 54001))
            val moved = runBlocking {
                reconnect(saved, { listOf(server) }) {
                    if (it === saved) throw IOException()
                    assertEquals(server.origin, it.origin)
                    assertSame(saved.pin, it.pin)
                    assertSame(saved.token, it.token)
                }
            }
            assertEquals(server.origin, moved.origin)
            assertEquals(HomeTransport(saved).progressKey, HomeTransport(moved).progressKey)
            assertSame(moved, runBlocking { reconnect(moved, { error("unexpected search") }, {}) })
        }
    }

    @Test
    fun reachableOrRevokedDoesNotTriggerDiscovery() {
        assertSame(saved, runBlocking { reconnect(saved, { error("unexpected search") }, {}) })
        assertThrows(AccessDenied::class.java) {
            runBlocking { reconnect(saved, { error("unexpected search") }, { throw AccessDenied() }) }
        }
    }

    @Test
    fun oldAddressReassignedAndSpoofedNameCannotChangeTrust() {
        val impostor = NearbyServer(name, homeOrigin("192.168.10.44"))
        val moved = runBlocking {
            reconnect(saved, { listOf(impostor, next, next) }) {
                assertSame(saved.pin, it.pin)
                assertSame(saved.token, it.token)
                if (it.origin != next.origin) throw SSLException("wrong key")
            }
        }
        assertEquals(next.origin, moved.origin)
        assertThrows(IOException::class.java) {
            runBlocking { reconnect(saved, { listOf(impostor) }, { throw SSLException("wrong key") }) }
        }
        assertEquals("192.168.10.17", saved.origin.host)
    }

    @Test
    fun emptySearchAndRevokedDeviceDoNotReplaceCredentials() {
        assertThrows(IOException::class.java) {
            runBlocking { reconnect(saved, { emptyList() }, { throw IOException() }) }
        }
        assertThrows(AccessDenied::class.java) {
            runBlocking {
                reconnect(saved, { listOf(next) }) {
                    if (it === saved) throw IOException()
                    throw AccessDenied()
                }
            }
        }
    }
}
