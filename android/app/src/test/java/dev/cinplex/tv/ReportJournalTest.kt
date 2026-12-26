package dev.cinplex.tv

import java.nio.file.Files
import org.junit.Assert.assertEquals
import org.junit.Assert.assertFalse
import org.junit.Assert.assertNull
import org.junit.Assert.assertTrue
import org.junit.Test

class ReportJournalTest {
    private var time = 0L
    private val journal = ReportJournal({ time }, { time })

    @Test
    fun audioTimesAreBoundToOneAction() {
        val clock = AudioStart(19311)
        assertEquals(AudioStart.Measurement("start", 3449, null), clock.advancing(22760))
        clock.expect("seek", 28568, 2)
        clock.expect("seek", 29241, 6)
        assertNull(clock.advancing(29243, 29250))
        assertEquals(AudioStart.Measurement("seek", 814, 6), clock.advancing(30055, 29250))
        clock.expect(null, 39494)
        assertNull(clock.advancing(40000))
        clock.expect("resume", 42715)
        assertEquals(AudioStart.Measurement("resume", 320, null), clock.advancing(43035))
        clock.expect("hdr", 55135, 8)
        assertEquals(AudioStart.Measurement("hdr", 3662, 8), clock.advancing(58797, 56800))
        clock.expect("track", 66288)
        assertNull(clock.advancing(66287))
        assertEquals(AudioStart.Measurement("track", 712, null), clock.advancing(67000))
        assertNull(clock.advancing(67250))
    }

    @Test
    fun fillingExcludesMixedIntervalsEvenBetweenSamples() {
        val activity = BufferActivity()
        assertFalse(activity.sample(true))
        assertTrue(activity.sample(true))
        activity.interrupt()
        assertFalse(activity.sample(true))
        assertTrue(activity.sample(true))
        assertFalse(activity.sample(false))
        assertFalse(activity.sample(true))
        assertTrue(activity.sample(true))
    }

    @Test
    fun latestDvSelectionSurvivesOnlyForTheCurrentVideoWithoutDuplicatingRecentEvents() {
        journal.event("video", "dv" to 7)
        journal.dv("Track", "code" to "dvhe.07.06")
        journal.dv("Attempt", "decoder" to "sample.dv")
        journal.dv("InitError", "decoder" to "sample.dv")
        journal.dv("Started", "decoder" to "another.dv")
        journal.event("sample")
        val fresh = journal.snapshot(false).decodeToString()
        assertEquals(1, fresh.lines().count { it.contains("dvStarted") })
        assertFalse(fresh.contains("timeMs"))
        time = 3_600_000L
        journal.event("sample")
        val snapshot = journal.snapshot(false).decodeToString()
        assertTrue(snapshot.contains("dvhe.07.06"))
        assertTrue(snapshot.contains("dvInitError"))
        assertTrue(snapshot.contains("another.dv"))
        assertTrue(snapshot.contains("\"timeMs\":0"))
        journal.event("video", "dv" to 8)
        journal.event("sample")
        assertFalse(journal.snapshot(false).decodeToString().contains("another.dv"))
    }

    @Test
    fun shortHistoryExpiresAndDoesNotWriteToDisk() {
        val folder = Files.createTempDirectory("cinplex-history")
        val file = folder.resolve("test.jsonl")
        try {
            journal.attach(file.toFile())
            journal.event("mark", "positionMs" to 123)
            time = 300_001
            journal.event("state", "state" to 3)
            journal.flush()
            assertFalse(Files.exists(file))
            val text = journal.snapshot(false).decodeToString()
            assertFalse(text.contains("mark"))
            assertTrue(text.contains("state"))
            journal.start()
            journal.event("mark", "positionMs" to 456)
            journal.flush()
            val restarted = ReportJournal()
            restarted.attach(file.toFile())
            assertTrue(restarted.saved)
            assertTrue(restarted.snapshot(true).decodeToString().contains("456"))
            time += 1_800_000
            journal.flush()
            assertFalse(journal.recording)
            journal.event("error", "code" to "LATE")
            assertFalse(journal.snapshot(true).decodeToString().contains("LATE"))
            journal.discard()
            assertFalse(Files.exists(file))
        } finally {
            Files.deleteIfExists(file)
            Files.deleteIfExists(folder)
        }
    }

    @Test
    fun detectsLateStopOnceAndIgnoresPauseOrSeek() {
        val watch = StallWatch()
        fun sample(position: Long, expected: Boolean = true) {
            time += 250
            watch.sample(journal, time, position, 4000, expected)
        }
        repeat(5) { sample(0) }
        repeat(8) { sample(100L, false) }
        repeat(8) { sample(500L) }
        repeat(10) { sample(750L + 250 * it) }
        repeat(10) { sample(3000L) }
        sample(3250)
        val lines = journal.snapshot(false).decodeToString().lines()
        assertEquals(1, lines.count { it.contains("stall") })
        assertEquals(1, lines.count { it.contains("resumed") })
    }
}
