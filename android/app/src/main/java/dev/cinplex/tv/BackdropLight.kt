package dev.cinplex.tv

import kotlin.math.abs
import kotlin.math.cos
import kotlin.math.exp
import kotlin.math.hypot
import kotlin.math.max
import kotlin.math.min
import kotlin.math.pow
import kotlin.math.roundToInt

// Градиент варианта D. Цвета зависят от фотографии, прозрачность краёв
// только от геометрии. Их можно менять независимо, без пересчёта на каждом кадре.
internal object BackdropLight {
    const val WIDTH = 320
    const val HEIGHT = 180
    const val PHOTO_WIDTH = 240
    const val PHOTO_HEIGHT = 135
    private const val PALETTE = .50
    private const val SAMPLES = 54
    private const val LINES = 30
    private const val COLS = 65
    private const val ROWS = 37
    private const val STEP = 7.5

    fun interface Source {
        fun pixel(x: Int, y: Int): Int
    }

    private fun smooth(t: Double): Double {
        val u = t.coerceIn(0.0, 1.0)
        return u * u * (3 - 2 * u)
    }

    private fun mix(a: Double, b: Double, t: Double) = a + (b - a) * t

    // До границ фотографии (25% слева и 75% сверху) маска полностью непрозрачна.
    private fun visible(x: Double, y: Double) =
        smooth((x - .257 - .08 * y) / .402) * smooth((.744 - y - .145 * (1 - x)) / .406)

    fun photoMask() = IntArray(PHOTO_WIDTH * PHOTO_HEIGHT) { i ->
        val x = (WIDTH - PHOTO_WIDTH + i % PHOTO_WIDTH + .5) / WIDTH
        val y = (i / PHOTO_WIDTH + .5) / HEIGHT
        (visible(x, y) * 255).roundToInt() shl 24
    }

    private class Peak(val hue: Double, val x: Double, val y: Double, val score: Double) {
        fun color(saturation: Double): DoubleArray {
            // Сохраняем шкалу галереи D. Палитра задаёт цвет в RGB 0..255,
            // локальный множитель 0..1 и светлота участвуют отдельно.
            fun channel(n: Int): Double {
                val k = (n + hue / 60) % 6
                return 255 * (1 - saturation * min(k, 4 - k).coerceIn(0.0, 1.0))
            }
            return doubleArrayOf(channel(5), channel(3), channel(1))
        }
    }

    private class Bin {
        var score = 0.0
        var x = 0.0
        var y = 0.0
        var offset = 0.0

        fun peak(index: Int): Peak {
            val divisor = if (score == 0.0) 1.0 else score
            return Peak((360 + index * STEP + offset / divisor) % 360, x / divisor, y / divisor, score)
        }
    }

    // Считаем оттенки до размытия, сохраняя центр каждого источника цвета.
    // Больше веса у видимых ярких деталей, меньше у телесных полутонов.
    private fun sample(bins: Array<Bin>, x: Double, y: Double, r: Double, g: Double, b: Double) {
        val peak = maxOf(r, g, b)
        val delta = peak - minOf(r, g, b)
        if (delta == 0.0 || peak <= 255 * .07) return
        val hue = when (peak) {
            r -> (g - b) / delta
            g -> (b - r) / delta + 2
            else -> (r - g) / delta + 4
        }.let { (360 + 60 * it) % 360 }
        val s = delta / peak
        val v = peak / 255
        val skin = smooth((hue - 3) / 10) * smooth((40 - hue) / 18) * (1 - smooth((s - .68) / .25))
        val weight = (.055 + .945 * visible(x, y).pow(1.25)) * s * s * s * v.pow(.75) *
            smooth((v - .07) / .2) * (1 - .8 * skin)
        if (weight <= 1e-5) return
        val center = (hue / STEP).roundToInt()
        for (i in center - 5..center + 5) {
            val distance = hue - i * STEP
            if (abs(distance) > 36) continue
            val q = weight * exp(-.5 * distance * distance / (13 * 13))
            val bin = bins[(i + bins.size) % bins.size]
            bin.score += q
            bin.x += q * x
            bin.y += q * y
            bin.offset += q * distance
        }
    }

    // Направление перехода следует за расположением двух оттенков. Если центры
    // близки, более холодный из них получает больший вес в тенях.
    private class Palette(peaks: List<Peak>) {
        private val a = peaks.maxBy { it.score }
        private val b = peaks.filter {
            val distance = abs(it.hue - a.hue)
            min(distance, 360 - distance) > 64 && it.score > .05 * a.score
        }.maxByOrNull { it.score } ?: a
        private val confidence = smooth(a.score / 18)
        private val main = a.color(.81 * confidence)
        private val accent = b.color(.80 * confidence)
        private val length = max(.01, hypot(b.x - a.x, b.y - a.y))
        private val spatial = smooth((length - .10) / .32)
        private fun warmth(h: Double) = cos(Math.toRadians(h - 32))
        private val cooler = (warmth(a.hue) - warmth(b.hue)) / 2
        private val warmAccent = max(0.0, -cooler)
        private val ax = mix(.66 * cooler, .66 * (b.x - a.x) / length, spatial)
        private val ay = mix(.86 * cooler, (b.y - a.y) / length * .40 + .90 * cooler, spatial)
        private val cx = mix(.51, (a.x + b.x) / 2, spatial)
        private val cy = mix(.48, (a.y + b.y) / 2, spatial)
        private val strength = if (a === b) 0.0 else (.97 - .17 * warmAccent) * smooth((b.score / a.score - .05) / .20)

        fun apply(grid: DoubleArray, index: Int, x: Double, y: Double) {
            val r = grid[index]
            val g = grid[index + 1]
            val b = grid[index + 2]
            val light = .22 * r + .69 * g + .09 * b
            val peak = maxOf(r, g, b)
            val colorScale = .95 / (peak - minOf(r, g, b) + .105 * peak + 1)
            val project = (x - cx) * ax + (y - cy) * ay
            val second = strength * smooth(.5 + (project - .28 * warmAccent) / .94)
            val visibility = visible(x, y)
            val ratio = PALETTE * (1 - .36 * visibility)
            for (k in 0..2) {
                val local = 1 - colorScale * (peak - grid[index + k])
                grid[index + k] = mix(local, mix(main[k], accent[k], second), ratio)
            }
            // Сначала усиливаем насыщенность, затем ограничиваем яркость под текстом.
            val center = luma(grid, index)
            var high = .6
            for (k in index..index + 2) {
                grid[k] = max(.035, center + 1.39 * (grid[k] - center))
                high = max(high, grid[k])
            }
            val level = light / (light + 58)
            val fade = smooth((y - .5) / .5)
            val amplitude = .95 - .36 * smooth(y / .59) + fade * (.22 + .25 * x) - .13 * visibility
            val intensity = amplitude * mix(24 + 119 * level, 73 + 38 * level, ratio)
            val power = 1.22 * (1 - 2.95 * second * (1 - second) * ratio)
            val gain = min(intensity * power / high, (58 + 29 * fade) / (luma(grid, index) + .001))
            for (k in 0..2) grid[index + k] = grid[index + k] * gain + if (k == 2) 13 else 7
        }

        private fun luma(grid: DoubleArray, i: Int) = .22 * grid[i] + .69 * grid[i + 1] + .09 * grid[i + 2]
    }

    private fun kernel(n: Int, center: Double, sigma: Double): DoubleArray {
        val values = DoubleArray(n) { i ->
            val t = ((i + .5) / n - center) / sigma
            exp(-.5 * t * t)
        }
        val total = values.sum()
        for (i in values.indices) values[i] /= total
        return values
    }

    private val horizontal = Array(COLS) { i ->
        val u = (i.toDouble() / (COLS - 1) - .25) / .75
        kernel(SAMPLES, u, .172 + .19 * max(0.0, -u))
    }
    private val vertical = Array(ROWS) { j ->
        val v = j.toDouble() / (ROWS - 1) / .75
        kernel(LINES, v, .224 + .22 * max(0.0, v - 1))
    }

    fun render(width: Int, height: Int, source: Source): IntArray {
        // Повторяем центральную обрезку ContentScale.Crop в области 16:9.
        val w = min(width.toDouble(), height * 16.0 / 9)
        val h = w * 9 / 16
        val bins = Array(48) { Bin() }
        val pass = DoubleArray(COLS * LINES * 3)
        for (j in 0 until LINES) {
            for (i in 0 until SAMPLES) {
                var r = 0.0
                var g = 0.0
                var b = 0.0
                for (dy in 0..1) {
                    for (dx in 0..1) {
                        val u = (i + .25 + dx * .5) / SAMPLES
                        val v = (j + .25 + dy * .5) / LINES
                        val p = source.pixel(((width - w) / 2 + w * u).toInt(), ((height - h) / 2 + h * v).toInt())
                        val red = (p shr 16 and 255).toDouble()
                        val green = (p shr 8 and 255).toDouble()
                        val blue = (p and 255).toDouble()
                        sample(bins, .25 + .75 * u, .75 * v, red, green, blue)
                        r += red * .25
                        g += green * .25
                        b += blue * .25
                    }
                }
                for (col in 0 until COLS) {
                    val weight = horizontal[col][i]
                    val k = 3 * (j * COLS + col)
                    pass[k] += weight * r
                    pass[k + 1] += weight * g
                    pass[k + 2] += weight * b
                }
            }
        }
        val palette = Palette(bins.mapIndexed { i, bin -> bin.peak(i) })
        val grid = DoubleArray(COLS * ROWS * 3)
        for (row in 0 until ROWS) {
            for (j in 0 until LINES) {
                val weight = vertical[row][j]
                for (i in 0 until COLS * 3) grid[row * COLS * 3 + i] += weight * pass[j * COLS * 3 + i]
            }
            for (i in 0 until COLS) {
                palette.apply(grid, (row * COLS + i) * 3, i.toDouble() / (COLS - 1), row.toDouble() / (ROWS - 1))
            }
        }
        return gradient(grid)
    }

    private fun gradient(grid: DoubleArray): IntArray {
        val pixels = IntArray(WIDTH * HEIGHT)
        var seed = 731
        for (j in 0 until HEIGHT) {
            for (i in 0 until WIDTH) {
                val x = (i + .5) / WIDTH
                val y = (j + .5) / HEIGHT
                val u = x * (COLS - 1)
                val v = y * (ROWS - 1)
                val dx = u - u.toInt()
                val dy = v - v.toInt()
                val top = (v.toInt() * COLS + u.toInt()) * 3
                val bottom = top + COLS * 3
                // Слабый детерминированный шум при округлении смягчает полосы.
                seed = seed * 1664525 + 1013904223
                val noise = ((seed ushr 8) / 16777216.0 - .5) * 1.25
                var pixel = 255
                for (k in 0..2) {
                    val a = mix(grid[top + k], grid[top + k + 3], dx)
                    val b = mix(grid[bottom + k], grid[bottom + k + 3], dx)
                    pixel = (pixel shl 8) or (mix(a, b, dy) + noise).roundToInt().coerceIn(0, 255)
                }
                pixels[j * WIDTH + i] = pixel
            }
        }
        return pixels
    }
}
