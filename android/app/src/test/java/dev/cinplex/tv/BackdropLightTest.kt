package dev.cinplex.tv

import dev.cinplex.tv.BackdropLight.HEIGHT
import dev.cinplex.tv.BackdropLight.PHOTO_HEIGHT
import dev.cinplex.tv.BackdropLight.PHOTO_WIDTH
import dev.cinplex.tv.BackdropLight.WIDTH
import kotlin.math.abs
import org.junit.Assert.assertArrayEquals
import org.junit.Assert.assertEquals
import org.junit.Assert.assertTrue
import org.junit.Test

class BackdropLightTest {
    @Test
    fun matchesGalleryDeepColorAtHalfPaletteInfluence() {
        val mask = BackdropLight.render(640, 360) { x, y ->
            when {
                x < 250 -> 0x991C36
                x >= 500 && y < 200 -> 0x1CBFD4
                else -> 0x192737
            }
        }

        // Контрольные точки на цветных прямоугольниках из галереи D 50%.
        // Допуск на шум округления и различия вычислений JVM и Canvas.
        fun check(x: Int, y: Int, red: Int, green: Int, blue: Int) {
            val p = mask[y * WIDTH + x]
            assertEquals(255, p ushr 24)
            assertTrue(abs(red - (p shr 16 and 255)) <= 2)
            assertTrue(abs(green - (p shr 8 and 255)) <= 2)
            assertTrue(abs(blue - (p and 255)) <= 2)
        }
        check(5, 5, 84, 30, 53)
        check(20, 80, 38, 39, 56)
        check(90, 155, 7, 81, 99)
        check(310, 175, 7, 97, 116)
    }

    @Test
    fun hidesBothEdgesAndLeavesUpperRightUnfiltered() {
        val colors = BackdropLight.render(1, 1) { x, y ->
            assertEquals(0, x + y)
            0x804222
        }
        assertTrue(colors.all { it ushr 24 == 255 })
        val mask = BackdropLight.photoMask()
        for (i in mask.indices) {
            val x = i % PHOTO_WIDTH
            val y = i / PHOTO_WIDTH
            if (x == 0 || y == PHOTO_HEIGHT - 1) assertEquals(0, mask[i])
            if (x > WIDTH / 2 && y < HEIGHT / 4) assertEquals(255, mask[i] ushr 24)
        }
        assertTrue(mask[HEIGHT / 2 * PHOTO_WIDTH + PHOTO_WIDTH - 1] ushr 24 in 1..254)
    }

    @Test
    fun ignoresPixelsOutsideCenterCropAndIsRepeatable() {
        val plain = BackdropLight.render(160, 90) { _, _ -> 0x8B0011 }
        val wide = BackdropLight.render(320, 90) { x, _ -> if (x in 80 until 240) 0x8B0011 else 0x00FFFF }
        val tall = BackdropLight.render(160, 180) { _, y -> if (y in 45 until 135) 0x8B0011 else 0x00FFFF }
        assertArrayEquals(plain, wide)
        assertArrayEquals(plain, tall)
    }

    @Test
    fun neutralPhotosStayNeutralAndDarkBehindLabels() {
        for (color in listOf(0, 0x010101, 0x808080, 0xFFFFFF)) {
            val mask = BackdropLight.render(1920, 1080) { _, _ -> color }
            for (p in mask) {
                assertEquals(255, p ushr 24)
                val r = p shr 16 and 255
                assertEquals(r, p shr 8 and 255)
                assertEquals(r + 6, p and 255)
                assertTrue(r < 100)
            }
        }
    }
}
