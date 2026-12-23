package dev.cinplex.tv

import kotlinx.coroutines.CompletableDeferred
import kotlinx.coroutines.CoroutineStart
import kotlinx.coroutines.async
import kotlinx.coroutines.awaitCancellation
import kotlinx.coroutines.cancelAndJoin
import kotlinx.coroutines.launch
import kotlinx.coroutines.runBlocking
import kotlinx.coroutines.yield
import org.junit.Assert.assertEquals
import org.junit.Assert.assertTrue
import org.junit.Test

class BackdropRequestsTest {
    @Test
    fun cacheScalesDownButDecoderKeepsThePreviousPixelLimit() {
        val mib = 1024 * 1024
        val xiaomi = ArtworkBudget(384L * mib)
        assertEquals(80 * mib, xiaomi.photos)
        assertEquals(32 * mib, xiaomi.tiles)
        for (heap in listOf(96, 128, 192, 256, 384, 512, 1024)) {
            val budget = ArtworkBudget(heap.toLong() * mib)
            assertEquals(minOf(112 * mib, (heap.toLong() * mib * 3 / 10).toInt()), budget.photos + budget.tiles)
            assertEquals(minOf(3840 * 2160, heap * mib / 8 / 6), budget.maxPhotoPixels)
        }
    }

    @Test
    fun onlyDistinctNeighborsInTheCurrentRowFollowTheLastDirection() {
        val position = HomePosition()
        val tiles = (1L..4L).map { Tile(Destination.Film(it, null), "Фильм $it") }
        val rows = listOf(HomeRow(Shelf.FILMS, CatalogPage(tiles, false)))
        fun setPhoto(i: Int, url: String?) {
            val title = CatalogTitle(i.toLong(), "", null, null, null, 1, 0, 0)
            position.previews[tiles[i].target] = PreviewInfo(Card(title, url, null))
        }
        tiles.indices.forEach { setPhoto(it, "p$it") }
        assertEquals(listOf("p1"), position.neighbors(tiles, 0))
        position.move(rows, 1, 0)
        assertEquals(listOf("p2", "p0"), position.neighbors(tiles, 1))
        position.move(rows, 1, 0)
        position.move(rows, -1, 0)
        assertEquals(listOf("p0", "p2"), position.neighbors(tiles, 1))
        setPhoto(2, "p0")
        assertEquals(listOf("p0"), position.neighbors(tiles, 1))
        setPhoto(0, null)
        setPhoto(2, "p1")
        assertEquals(emptyList<String>(), position.neighbors(tiles, 1))
    }

    @Test(timeout = 5000)
    fun focusTakesOverInFlightNeighborWithoutStartingTheSecondOne() = runBlocking {
        val started = CompletableDeferred<Unit>()
        val release = CompletableDeferred<Unit>()
        val reads = mutableListOf<String>()
        val requests = BackdropRequests(this, { null }) { url ->
            reads.add(url)
            started.complete(Unit)
            release.await()
            url
        }
        val warm = launch { requests.warm(listOf("right", "left")) }
        started.await()
        warm.cancelAndJoin()
        requests.focus("right")
        val selected = async(start = CoroutineStart.UNDISPATCHED) { requests.selected("right", true) }
        release.complete(Unit)
        assertEquals("right", selected.await())
        assertEquals(listOf("right"), reads)
    }

    @Test(timeout = 5000)
    fun changedDirectionCancelsOldWorkAndSkipsCachedPhotos() = runBlocking {
        val started = CompletableDeferred<Unit>()
        val cancelled = CompletableDeferred<Unit>()
        val reads = mutableListOf<String>()
        val requests = BackdropRequests(this, { if (it == "cached") it else null }) { url ->
            reads.add(url)
            if (url == "old") {
                started.complete(Unit)
                try {
                    awaitCancellation()
                } finally {
                    cancelled.complete(Unit)
                }
            }
            url
        }
        val warm = launch { requests.warm(listOf("old", "unused")) }
        started.await()
        warm.cancelAndJoin()
        requests.focus("latest")
        assertEquals("latest", requests.selected("latest", false))
        cancelled.await()
        requests.warm(listOf("cached", "next"))
        assertEquals(listOf("old", "latest", "next"), reads)
    }

    @Test(timeout = 5000)
    fun newMetadataKeepsTheFirstReadAndWarmsOneNeighborAtATime() = runBlocking {
        val started = CompletableDeferred<Unit>()
        val release = CompletableDeferred<Unit>()
        val reads = mutableListOf<String>()
        val requests = BackdropRequests(this, { null }) { url ->
            reads.add(url)
            started.complete(Unit)
            release.await()
            url
        }
        val old = launch { requests.warm(listOf("a")) }
        started.await()
        old.cancelAndJoin()
        val updated = launch { requests.warm(listOf("a", "b")) }
        yield()
        assertEquals(listOf("a"), reads)
        release.complete(Unit)
        updated.join()
        assertEquals(listOf("a", "b"), reads)
    }

    @Test(timeout = 5000)
    fun duplicateRequestsUseTheFirstDecodedResultWithoutBlockingOtherPhotos() = runBlocking {
        val queue = ArtworkQueue()
        val release = CompletableDeferred<Unit>()
        val cache = mutableMapOf<String, String>()
        val reads = mutableListOf<String>()
        fun load(url: String) = async(start = CoroutineStart.UNDISPATCHED) {
            queue.read(ArtKind.BACKDROP, url, { cache[url] }) {
                reads.add(url)
                if (url == "a") release.await()
                url.also { cache[url] = it }
            }
        }
        val first = load("a")
        val duplicate = load("a")
        assertEquals("b", load("b").await())
        release.complete(Unit)
        assertEquals("a", first.await())
        assertEquals("a", duplicate.await())
        assertEquals(listOf("a", "b"), reads)
    }

    @Test(timeout = 5000)
    fun clearingBeforePlayCancelsRunningAndQueuedWorkAndAllowsReturn() = runBlocking {
        val queue = ArtworkQueue()
        val started = mutableListOf<Int>()
        val jobs = (1..5).map { id ->
            launch(start = CoroutineStart.UNDISPATCHED) {
                queue.read(if (id == 1) ArtKind.BACKDROP else ArtKind.COVER, "image${minOf(4, id)}") {
                    started.add(id)
                    awaitCancellation()
                }
            }
        }
        queue.cancelAll()
        jobs.forEach { it.join() }
        assertTrue(jobs.all { it.isCancelled })
        assertEquals(listOf(1, 2), started)
        assertEquals("back", queue.read(ArtKind.BACKDROP, "image1") { "back" })
    }
}
