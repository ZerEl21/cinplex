package dev.cinplex.tv

import java.nio.ByteBuffer
import org.junit.Assert.assertArrayEquals
import org.junit.Assert.assertEquals
import org.junit.Assert.assertFalse
import org.junit.Assert.assertNull
import org.junit.Assert.assertThrows
import org.junit.Assert.assertTrue
import org.junit.Test

class DiscDvFramesTest {
    private val source = Analysis(
        false, 300_000L, "HEVC", 3840, 2160, emptyList(), emptyList(),
        container = "M2TS", fps = 24000.0 / 1001, pq = true, hdr10 = true, dolbyVision = true,
        dvProfile = 7, dvSeparate = true, dvLayer = "MEL"
    )
    private val clip = Video("00001.m2ts", "/media/1/v", analysis = source)
    private fun nal(type: Int, vararg data: Byte) = byteArrayOf(0, 0, 0, 1, (type * 2).toByte(), 1, *data)
    private val aud = nal(35, 16)
    private val config = nal(32, 1) + nal(33, 2) + nal(34, 3)
    private val key = aud + config + nal(39, 3, 4) + nal(20, -128, 9)
    private val delta = aud + nal(1, -128, 3) + nal(1, 0, 2)
    private val rpu = nal(62, 25, 1, 2, 3, 4, 5, 6, 7, 8, 9, 10, -128)
    private val frames = mutableListOf<Pair<Long, ByteArray>>()
    private val queue = DiscDvFrames { b, e ->
        val bytes = b.bytes.data.copyOfRange(0, b.endOfPicture) + e.data.copyOf(e.size) +
            b.bytes.data.copyOfRange(b.endOfPicture, b.bytes.size)
        frames.add(b.timeUs to bytes)
    }

    private fun DiscDvFrames.Input.push(time: Long, data: ByteArray) {
        start(time)
        for (i in data.indices) consume(data, i, 1)
        finish()
    }

    @Test
    fun onlyAnalyzedDiscOrMontageCanMerge() {
        assertEquals(6, clip.discDvPlan()?.level)
        val feature = clip.copy(name = "Фильм", transportStream = false, montage = Montage("v", emptyList()))
        assertEquals(9, feature.copy(analysis = source.copy(dvLayer = "FEL", fps = 59.94)).discDvPlan()?.level)
        assertNull(feature.copy(montage = null).discDvPlan())
        for (invalid in listOf(
            null, source.copy(preliminary = true), source.copy(hdr10 = false), source.copy(dvLayer = null),
            source.copy(container = "MKV"), source.copy(fps = null), source.copy(dvSeparate = false),
            source.copy(dvProfile = 8), source.copy(width = 1920), source.copy(fps = Double.NaN)
        )) {
            assertNull(clip.copy(analysis = invalid).discDvPlan())
        }
        val plan = requireNotNull(clip.discDvPlan())
        assertFalse(plan.bypass)
        assertTrue(plan.fallback())
        assertTrue(plan.bypass)
        assertFalse(plan.fallback())
        assertFalse(requireNotNull(clip.discDvPlan()).bypass)
    }

    @Test
    fun preserveBaseWrapElAndPutOneRpuBeforeEos() {
        val eos = nal(36)
        val el = aud + config + nal(20, -128, 2, 0, 0, 3, 1)
        queue.bl.push(11, key + eos)
        queue.el.push(11, el + rpu.copyOfRange(1, rpu.size) + eos)
        val expected = listOf(nal(32, 1), nal(33, 2), nal(34, 3), nal(20, -128, 2, 0, 0, 3, 1))
            .fold(key) { acc, unit -> acc + byteArrayOf(0, 0, 1, 126, 1) + unit.copyOfRange(4, unit.size) }
        val sample = frames.single().second
        assertArrayEquals(expected + rpu + eos, sample)
        val base = ByteBuffer.wrap(sample.copyOf())
        assertTrue(Hdr10Filter().strip(base, removeDiscDv = true, removePlus = false))
        assertArrayEquals(key + eos, base.array().copyOf(base.limit()))
        val replacement = nal(62, 25, 8, -128)
        val filter = Dv7Converter {
            assertArrayEquals(rpu, ByteArray(it.remaining()).also(it::get))
            ByteBuffer.wrap(replacement)
        }
        val data = ByteBuffer.wrap(sample)
        assertTrue(filter.convert(data))
        assertArrayEquals(key + replacement + eos, sample.copyOf(data.limit()))
    }

    @Test
    fun preserveDecodeOrderAcrossBFramesAndUnevenArrival() {
        queue.el.push(100, key + rpu)
        queue.el.push(130, delta + rpu)
        queue.bl.push(100, key)
        queue.bl.push(130, delta)
        queue.bl.push(110, delta)
        queue.bl.push(120, delta)
        queue.el.push(110, delta + rpu)
        queue.el.push(120, delta + rpu)
        queue.el.end()
        queue.bl.end()
        assertEquals(listOf(100L, 130L, 110L, 120L), frames.map { it.first })
    }

    @Test
    fun seekIntoSecondHalfOfPairAndRepeatedClipNeverReuseOldFrames() {
        queue.bl.push(100, key)
        queue.el.start(100)
        queue.el.consume(key, 0, 4)
        queue.reset()
        queue.el.finish()
        queue.el.push(100, key + rpu)
        queue.bl.push(105, delta)
        queue.el.push(105, delta + rpu)
        queue.bl.push(120, key)
        queue.el.push(120, key + rpu)
        queue.reset()
        queue.bl.push(80, key)
        queue.el.push(100, key + rpu)
        queue.bl.push(100, key)
        assertEquals(listOf(120L, 100L), frames.map { it.first })
    }

    @Test
    fun secondKeyBeforeOtherLayerDoesNotReplaceFirstCompletePair() {
        queue.bl.push(100, key)
        queue.bl.push(110, key)
        queue.el.push(100, key + rpu)
        queue.el.push(110, key + rpu)
        assertEquals(listOf(100L, 110L), frames.map { it.first })
    }

    @Test
    fun stopOnMissingPartnerAfterSyncInsteadOfApplyingNeighbourRpu() {
        queue.bl.push(100, key)
        queue.el.push(100, key + rpu)
        queue.bl.push(102, delta)
        assertThrows(DiscDvException::class.java) { queue.el.push(103, delta + rpu) }
        assertEquals(1, frames.size)
        queue.reset()
        queue.bl.push(105, key)
        queue.bl.end()
        assertThrows(DiscDvException::class.java) { queue.el.end() }
    }

    @Test
    fun rejectAmbiguousPayloadAndBoundMemory() {
        for (bad in listOf(key, key + rpu + rpu, key + rpu + key, key + rpu.copyOf(rpu.size - 1), config + rpu)) {
            queue.reset()
            queue.bl.push(0, key)
            assertThrows(DiscDvException::class.java) { queue.el.push(0, bad) }
        }
        queue.reset()
        queue.bl.push(0, key)
        queue.el.push(0, key + rpu)
        assertThrows(DiscDvException::class.java) { repeat(20) { queue.bl.push(it.toLong(), delta) } }
        queue.reset()
        queue.bl.start(0)
        val block = ByteArray(128 * 1024)
        assertThrows(DiscDvException::class.java) { repeat(33) { queue.bl.consume(block, 0, block.size) } }
        assertEquals(1, frames.size)
    }
}
