package dev.cinplex.tv

import org.junit.Assert.assertEquals
import org.junit.Assert.assertFalse
import org.junit.Assert.assertTrue
import org.junit.Test

class LaunchTest {
    @Test
    fun earlyContentKeepsTheWholePauseAndTransition() {
        val sequence = LaunchSequence()
        assertEquals(1238L, LaunchSequence.REVEAL)
        for (t in listOf(0L, 200L, 1225L, 1238L, 1660L, 1795L, 1965L, 1970L, 2297L, 2465L)) {
            assertEquals(t, sequence.frame(t, true))
        }
        assertFalse(sequence.timedOut)
    }

    @Test
    fun delayedContentHoldsBeforePressAndNeverRestarts() {
        val sequence = LaunchSequence()
        assertEquals(1795L, sequence.frame(2000L, false))
        assertEquals(1795L, sequence.frame(2900L, true))
        assertEquals(1965L, sequence.frame(3070L, false))
        assertEquals(2465L, sequence.frame(3570L, true))
        assertFalse(sequence.timedOut)
    }

    @Test
    fun slowServerCannotTrapTheViewer() {
        val sequence = LaunchSequence()
        assertEquals(1795L, sequence.frame(3800L, false))
        assertTrue(sequence.timedOut)
        assertEquals(2465L, sequence.frame(4470L, false))
        assertEquals(2465L, sequence.frame(5000L, true))
    }

    @Test
    fun firstSceneNeedsBothHeaderPartsAndDistinctVisibleCovers() {
        val launch = LaunchState()
        launch.coversNeeded = 2
        launch.covers.add(Shelf.FILMS to 0)
        launch.covers.add(Shelf.FILMS to 0)
        launch.titleReady = true
        launch.backgroundReady = true
        assertFalse(launch.ready)
        launch.covers.add(Shelf.SHOWS to 0)
        assertTrue(launch.ready)
        launch.titleReady = false
        assertFalse(launch.ready)
        launch.destinationReady = true
        assertTrue(launch.ready)
    }

    @Test
    fun emptyLibraryHasMenuWithoutCovers() {
        val launch = LaunchState()
        launch.coversNeeded = 0
        launch.titleReady = true
        assertFalse(launch.ready)
        launch.backgroundReady = true
        assertTrue(launch.ready)
    }

    @Test
    fun settingsReturnToOriginAndFileSelectionStaysVisible() {
        assertEquals(SettingsPage.NETWORK, SettingsPage.FORGET.parent)
        assertEquals(1, SettingsPage.FORGET.row)
        assertEquals(SettingsPage.BUFFER, SettingsPage.BLOCK.parent)
        assertEquals(1, SettingsPage.BLOCK.row)
        for (size in listOf(7, 8)) {
            for (count in 1..40) {
                for (i in 0 until count) {
                    val first = fileStart(count, i, size)
                    assertTrue(i in first until first + size)
                    assertTrue(first in 0..maxOf(0, count - size))
                }
            }
        }
    }
}
