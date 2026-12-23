package dev.cinplex.tv

import java.io.IOException
import java.nio.file.Files
import java.util.concurrent.CountDownLatch
import java.util.concurrent.TimeUnit
import kotlinx.coroutines.runBlocking
import org.junit.Assert.assertEquals
import org.junit.Assert.assertFalse
import org.junit.Assert.assertTrue
import org.junit.Test

class WatchTest {
    private val session = WatchSession(11, "12345678-0000-0000-0000-000000000001", 0)
    private val sent = mutableListOf<WatchUpdate>()
    private val tracker = WatchTracker(session) { sent += it }

    @Test
    fun firstThirtySecondsPeriodicPauseAndNaturalEnd() {
        for (ms in listOf(0L, 10_000L, 20_000L, 29_999L)) {
            tracker.sample(ms, 60_000, ready = true, playing = true)
            tracker.save()
        }
        assertTrue(sent.isEmpty())
        for (ms in listOf(30_000L, 39_999L, 40_000L, 41_777L)) {
            tracker.sample(ms, 60_000, ready = true, playing = true)
        }
        tracker.save()
        tracker.finish(ended = true, failed = false)
        tracker.save()
        tracker.finish(ended = false, failed = false)
        assertEquals(listOf(30_000L, 40_000L, 41_777L, 41_777L), sent.map { it.positionMs })
        assertEquals(listOf("save", "save", "save", "ended"), sent.map { it.event })
        assertEquals(listOf(1L, 2L, 3L, 4L), sent.map { it.sequence })
    }

    @Test
    fun pausedSeekAndFailedSeekNeverCountAsWatchingTheEnd() {
        tracker.sample(45_000, 120_000, ready = true, playing = true)
        tracker.seek()
        tracker.sample(117_000, 120_000, ready = false, playing = false)
        tracker.save()
        assertEquals(45_000L, tracker.position)
        tracker.sample(116_500, 120_000, ready = true, playing = false)
        assertEquals(116_500L, sent.last().positionMs)
        tracker.finish(ended = false, failed = false)
        assertEquals("stop", sent.last().event)
        val again = WatchTracker(session.copy(positionMs = 116_500)) { sent += it }
        again.sample(116_500, 120_000, ready = true, playing = false)
        again.seek()
        again.sample(0, -1, ready = false, playing = false)
        again.finish(ended = false, failed = true)
        assertEquals(116_500L, sent.last().positionMs)
        assertEquals("stop", sent.last().event)
    }

    @Test
    fun connectionLostNearEndKeepsLastConfirmedPositionOnExit() {
        tracker.sample(99_000, 100_000, ready = true, playing = true)
        tracker.sample(0, -1, ready = false, playing = false)
        tracker.save()
        tracker.finish(ended = false, failed = true)
        tracker.save()
        assertEquals("stop", sent.last().event)
        assertEquals(99_000L, sent.last().positionMs)
    }

    @Test
    fun cancelledLaunchAndRewindIntoOpening() {
        val cancelled = WatchTracker(session.copy(positionMs = 800_000)) { sent += it }
        cancelled.finish(ended = false, failed = true)
        assertEquals(0L, sent.single().positionMs)
        val again = WatchTracker(session.copy(positionMs = 800_000)) { sent += it }
        again.seek()
        again.sample(5_000, 900_000, ready = true, playing = true)
        again.sample(30_000, 900_000, ready = true, playing = true)
        assertEquals(30_000L, sent.last().positionMs)
    }

    @Test
    fun foregroundAndBackAfterRewind() {
        val resumed = WatchTracker(session.copy(positionMs = 1_200_000)) { sent += it }
        assertEquals(1_200_000L, resumed.position)
        resumed.seek()
        resumed.sample(60_000, 90_000, ready = true, playing = true)
        resumed.sample(61_000, 90_000, ready = true, playing = true)
        resumed.save()
        resumed.sample(86_000, 90_000, ready = true, playing = true)
        resumed.finish(ended = false, failed = false)
        assertEquals("exit", sent.last().event)
        assertEquals(86_000L, sent.last().positionMs)
        assertEquals(60_000L, sent.first().positionMs)
    }

    private val update = WatchUpdate(11, session.id, 1, 50_000, 60_000, "save")

    @Test
    fun offlineReplayBeforeNewSessionSurvivesProcessRestart() = runBlocking {
        val folder = Files.createTempDirectory("watch").toFile()
        var online = false
        val remote = object : WatchTransport {
            override fun report(update: WatchUpdate) {
                if (!online) throw IOException()
                sent += update
            }

            override fun start(variant: Long, version: String): WatchSession {
                assertEquals("token", version)
                return session.copy(positionMs = sent.single().positionMs)
            }
        }
        try {
            val first = WatchSync(folder, remote)
            first.enqueue(update).join()
            val final = update.copy(sequence = 2, positionMs = 42_000, event = "exit")
            first.enqueue(final).join()
            assertEquals(1, folder.list()!!.size)
            online = true
            val next = WatchSync(folder, remote)
            val video = next.begin(11, Video("sample", "https://example.invalid/media/11/token"))
            assertEquals(42_000L, video.session?.positionMs)
            next.retry()
            assertEquals(listOf(final), sent)
            assertTrue(folder.list()!!.isEmpty())
        } finally {
            folder.deleteRecursively()
        }
        Unit
    }

    @Test
    fun oldResponseCannotRemoveNewerLocalPoint() = runBlocking {
        val folder = Files.createTempDirectory("watch").toFile()
        val started = CountDownLatch(1)
        val release = CountDownLatch(1)
        val remote = object : WatchTransport {
            override fun start(variant: Long, version: String) = session

            override fun report(update: WatchUpdate) {
                if (update.sequence == 1L) {
                    started.countDown()
                    check(release.await(5, TimeUnit.SECONDS))
                }
                sent += update
            }
        }
        try {
            val sync = WatchSync(folder, remote)
            val first = sync.enqueue(update)
            assertTrue(started.await(5, TimeUnit.SECONDS))
            val second = sync.enqueue(update.copy(sequence = 2, event = "exit"))
            assertFalse(second.isCompleted)
            release.countDown()
            first.join()
            second.join()
            assertEquals(listOf("save", "exit"), sent.map { it.event })
            assertTrue(folder.list()!!.isEmpty())
        } finally {
            release.countDown()
            folder.deleteRecursively()
        }
        Unit
    }
}
