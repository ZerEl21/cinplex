package dev.cinplex.tv

import androidx.compose.runtime.saveable.Saver
import androidx.compose.runtime.saveable.SaverScope
import java.io.ByteArrayInputStream
import java.io.ByteArrayOutputStream
import java.io.ObjectInputStream
import java.io.ObjectOutputStream
import org.junit.Assert.assertEquals
import org.junit.Assert.assertFalse
import org.junit.Assert.assertNull
import org.junit.Assert.assertTrue
import org.junit.Test

class ReturnToTvTest {
    private val file = Video("Пример", "https://example.invalid/media/42/v1", variantId = 42)

    @Test
    fun onlyExplicitPlayStartsVideoEvenIfHomePrecedesNetworkResponse() {
        val state = PlaybackState(null)
        state.request()
        state.start(file)
        assertTrue(state.takeAutoPlay())
        state.background()
        assertTrue(state.open)
        assertFalse(state.takeAutoPlay())
        state.close()
        assertNull(state.snapshot())

        state.request()
        state.background()
        state.start(file)
        assertFalse(state.takeAutoPlay())
        val controls = PlayerControls(paused = true)
        assertTrue(controls.visible)
        assertNull(controls.timeout(playing = false))
        assertTrue(controls.toggle(playWhenReady = false))
    }

    @Test
    fun restoredTaskRequiresSameVersionAndVariantAndNeverRequestsPlay() {
        val state = PlaybackState(null)
        state.request()
        state.start(file)
        state.position = 12_345
        val saved = checkNotNull(state.snapshot())
        val restored = PlaybackState(null, saved)
        assertTrue(restored.open)
        assertEquals(saved, restored.snapshot())
        assertFalse(restored.restore(file.copy(variantId = 43)))
        assertFalse(restored.restore(file.copy(uri = file.uri + "2")))
        assertTrue(restored.restore(file.copy(uri = "https://moved.invalid/media/42/v1")))
        assertEquals(12_345L, restored.position)
        assertFalse(restored.takeAutoPlay())
    }

    @Test
    fun backgroundNearEndKeepsSessionAndSequenceWithoutCompletion() {
        val sent = mutableListOf<WatchUpdate>()
        val session = WatchSession(42, "session", 0)
        val tracker = WatchTracker(session) { sent += it }
        tracker.sample(99_000, 100_000, ready = true, playing = true)
        tracker.save()
        tracker.background()
        val paused = tracker.checkpoint()
        val resumed = WatchTracker(session.copy(positionMs = tracker.position), paused) { sent += it }
        resumed.sample(0, -1, ready = false, playing = false)
        resumed.save()
        assertEquals(99_000L, resumed.position)
        assertTrue(sent.all { it.event == "save" && it.session == session.id })
        assertEquals(listOf(1L, 2L, 3L), sent.map { it.sequence })
        resumed.finish(ended = false, failed = false)
        assertEquals("exit", sent.last().event)
    }

    @Test
    fun backgroundDuringSeekReturnsToConfirmedPosition() {
        val sent = mutableListOf<WatchUpdate>()
        val tracker = WatchTracker(WatchSession(42, "session", 60_000)) { sent += it }
        tracker.sample(65_000, 100_000, ready = true, playing = true)
        tracker.seek()
        tracker.sample(98_000, 100_000, ready = false, playing = false)
        tracker.background()
        assertEquals(65_000L, sent.single().positionMs)
        assertEquals("save", sent.single().event)
        tracker.sample(65_000, 100_000, ready = true, playing = false)
        tracker.finish(ended = false, failed = false)
        assertEquals("stop", sent.last().event)
    }

    @Test
    fun savedTaskRemembersRowsAndEpisodeButDoesNotRepeatMarking() {
        val home = HomePosition()
        val film = Destination.Film(71, 23)
        home.selections[Shelf.FILMS] = film
        home.selections[Shelf.MENU] = Destination.Settings
        home.shelf = Shelf.FILMS
        home.rows = listOf(HomeRow(Shelf.FILMS, CatalogPage(listOf(Tile(film, "Фильм")), true)).apply { offset = 80 })
        val restored = roundTrip(homeSaver, home)
        assertEquals(home.selections.toMap(), restored.selections.toMap())
        assertEquals(Shelf.FILMS, restored.shelf)
        assertEquals(80, restored.offsets()[Shelf.FILMS])
        assertNull(restored.rows)

        val show = DetailPosition(Destination.Show(8)).apply { season = 2 }
        val page = DetailPosition(Destination.Show(8, 2)).apply {
            episode = 17
            episodeCopies[17] = 42
            marking = true
        }
        val stack = roundTrip(stackSaver, listOf(show, page))
        assertEquals(2, stack.first().season)
        assertEquals(17L, stack.last().episode)
        assertEquals(42L, stack.last().episodeCopies[17])
        assertFalse(stack.last().marking)
    }

    @Test
    fun folderPathStopsAtMissingFolderAndRestoresSelection() {
        val path = FolderPath()
        val folder = SampleLibrary.list(null).single()
        path.levels = listOf(Level(null, folder.id), Level(folder, 2))
        val restored = roundTrip(folderSaver, path)
        restored.resolved(restored.resolve(SampleLibrary, checkNotNull(restored.pending)))
        assertEquals(folder, restored.levels.last().folder)
        assertEquals(2L, restored.levels.last().focus)
        assertEquals(1, path.resolve(SampleLibrary, longArrayOf(91, 2)).size)
    }

    @Suppress("UNCHECKED_CAST")
    private fun <T, S : Any> roundTrip(saver: Saver<T, S>, original: T): T {
        val saved = with(saver) { SaverScope { true }.save(original) }
        val bytes = ByteArrayOutputStream()
        ObjectOutputStream(bytes).use { it.writeObject(saved) }
        val copy = ObjectInputStream(ByteArrayInputStream(bytes.toByteArray())).use { it.readObject() }
        return checkNotNull(saver.restore(copy as S))
    }
}
