package dev.cinplex.tv

import kotlinx.coroutines.CompletableDeferred
import kotlinx.coroutines.runBlocking
import kotlinx.coroutines.withTimeout
import org.junit.Assert.assertEquals
import org.junit.Test

class SelectPressTest {
    @Test
    fun holdDoesNotWaitForReleaseAndNeverPlaysOnRelease() = runBlocking {
        val press = SelectPress(this, 30)
        val marked = CompletableDeferred<Unit>()
        var changes = 0
        val hold: () -> Unit = {
            changes++
            marked.complete(Unit)
        }
        press.down(1, 0, hold)
        withTimeout(2000) { marked.await() }
        assertEquals(1, changes)
        press.up(1, 500, { error("Unexpected playback") }, hold)
        assertEquals(1, changes)
    }

    @Test
    fun shortTapDelayedTimerCancellationAndOrphanRelease() = runBlocking {
        val press = SelectPress(this, 500)
        val events = mutableListOf<String>()
        val tap: () -> Unit = { events.add("play") }
        val hold: () -> Unit = { events.add("mark") }
        press.down(1, 0, hold)
        press.up(1, 499, tap, hold)
        press.down(2, 0, hold)
        press.up(2, 500, tap, hold)
        press.down(3, 0, hold)
        press.cancel()
        press.up(3, 650, tap, hold)
        press.up(4, 250, tap, hold)
        assertEquals(listOf("play", "mark"), events)
    }
}
