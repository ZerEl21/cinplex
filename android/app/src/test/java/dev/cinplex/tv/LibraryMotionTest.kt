package dev.cinplex.tv

import androidx.compose.ui.unit.IntSize
import kotlin.math.ceil
import kotlinx.coroutines.CompletableDeferred
import kotlinx.coroutines.CoroutineStart
import kotlinx.coroutines.joinAll
import kotlinx.coroutines.launch
import kotlinx.coroutines.runBlocking
import org.junit.Assert.assertEquals
import org.junit.Assert.assertTrue
import org.junit.Test

class LibraryMotionTest {
    @Test
    fun photoCanPassQueuedCoversWithoutOpeningAThirdConnection() = runBlocking {
        val queue = ArtworkQueue()
        val started = mutableListOf<Int>()
        val release = CompletableDeferred<Unit>()
        val jobs = (1..10).map { id ->
            launch(start = CoroutineStart.UNDISPATCHED) {
                queue.read(if (id == 10) ArtKind.BACKDROP else ArtKind.COVER, "image$id") {
                    started.add(id)
                    release.await()
                }
            }
        }
        assertEquals(listOf(1, 2), started)
        release.complete(Unit)
        jobs.joinAll()
        assertTrue(started.indexOf(10) in 2..3)
        assertEquals((1..10).toList(), started.sorted())
    }

    @Test
    fun upperPostersMoveAtMostEightPercentOfScreenPerFrameAt60Hz() {
        // Берём моменты обновления экрана, включая последний неполный интервал.
        val frameMs = 1000f / 60f
        val frames = ceil(ShelfMotion.DURATION_MS / frameMs).toInt()
        assertEquals(17, frames)
        val positions = (0..frames).map {
            val fraction = (it * frameMs / ShelfMotion.DURATION_MS).coerceAtMost(1f)
            ShelfMotion.headingY(-ShelfMotion.easing.transform(fraction))
        }
        val steps = positions.zipWithNext { a, b -> a - b }
        assertTrue(steps.all { it > 0f && it <= 540f * .08f })
        assertEquals(470f, steps.sum(), .01f)
        assertTrue(steps.zipWithNext().all { (a, b) -> kotlin.math.abs(a - b) < 10f })
    }

    @Test
    fun lightSpreadsFromTheCenterWithoutChangingTheFinalColors() {
        for (i in 0..20) {
            val distance = i / 20f
            val alpha = (0..100).map { LightMotion.alpha(it / 100f, distance) }
            assertEquals(0f, alpha.first(), 0f)
            assertEquals(1f, alpha.last(), 0f)
            assertTrue(alpha.zipWithNext().all { (a, b) -> b - a in 0f..0.021f })
        }
        assertTrue(LightMotion.alpha(.5f, 0f) > LightMotion.alpha(.5f, .5f))
        assertTrue(LightMotion.alpha(.5f, .5f) > LightMotion.alpha(.5f, 1f))
    }

    @Test
    fun decodeOnlyDropsPixelsThatWillNotBeDisplayedUnlessMemoryRequiresIt() {
        val fullHd = IntSize(1920, 1080)
        val ultraHd = IntSize(3840, 2160)
        val budget = 3840 * 2160
        assertEquals(2, photoSample(3840, 2160, fullHd, budget))
        assertEquals(1, photoSample(3840, 2160, ultraHd, budget))
        assertEquals(1, photoSample(3840, 2160, IntSize.Zero, budget))
        assertEquals(1, photoSample(3840, 1600, fullHd, budget))
        assertEquals(1, photoSample(1920, 1080, fullHd, budget))
        assertEquals(2, photoSample(3840, 2160, ultraHd, budget / 4))
        assertEquals(4, photoSample(7680, 4320, fullHd, budget))
    }
}
