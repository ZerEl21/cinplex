package dev.cinplex.tv

import android.graphics.Bitmap
import android.graphics.BitmapShader
import android.graphics.Canvas
import android.graphics.ComposeShader
import android.graphics.Paint
import android.graphics.PorterDuff
import android.graphics.RadialGradient
import android.graphics.RectF
import android.graphics.Shader
import androidx.compose.animation.core.Animatable
import androidx.compose.animation.core.LinearEasing
import androidx.compose.animation.core.tween
import androidx.compose.foundation.layout.fillMaxSize
import androidx.compose.runtime.Composable
import androidx.compose.runtime.LaunchedEffect
import androidx.compose.runtime.getValue
import androidx.compose.runtime.mutableStateOf
import androidx.compose.runtime.remember
import androidx.compose.runtime.setValue
import androidx.compose.ui.Modifier
import androidx.compose.ui.graphics.ImageBitmap
import androidx.compose.ui.graphics.asAndroidBitmap
import androidx.compose.ui.graphics.drawscope.drawIntoCanvas
import androidx.compose.ui.graphics.nativeCanvas
import androidx.core.graphics.createBitmap
import androidx.core.graphics.get
import androidx.core.graphics.withScale
import kotlin.math.hypot
import kotlin.math.roundToInt

internal object LightMotion {
    const val DURATION_MS = 850

    // У каждого участка своя плавная кривая. Чем дальше от источника
    // света, тем позже меняется цвет. У волны нет резкой границы.
    fun alpha(time: Float, distance: Float): Float {
        val t = ((time - .25f * distance) / .75f).coerceIn(0f, 1f)
        return t * t * (3 - 2 * t)
    }
}

// Ищем светлое пятно на самой заливке, вне непрозрачной части фотографии.
// Все координаты и снимки прерванного перехода — в масштабе 320×180.
private class LightFrame(val target: Bitmap, val previous: Bitmap? = null) {
    private val w = target.width.toFloat()
    private val h = target.height.toFloat()
    private val bounds = RectF(0f, 0f, w, h)
    private val paint = Paint(Paint.FILTER_BITMAP_FLAG)
    private val colors = IntArray(13)
    private val light = BitmapShader(target, Shader.TileMode.CLAMP, Shader.TileMode.CLAMP)
    private val center = (0 until 8 * 5).filter { it % 8 < 3 || it / 8 >= 3 }.maxBy {
        val pixel = target[((it % 8 + .5f) * w / 8).toInt(), ((it / 8 + .5f) * h / 5).toInt()]
        maxOf(pixel shr 16 and 255, pixel shr 8 and 255, pixel and 255)
    }
    private val x = (center % 8 + .5f) * w / 8
    private val y = (center / 8 + .5f) * h / 5
    private val radius = hypot(maxOf(x, w - x), maxOf(y, h - y))

    fun draw(canvas: Canvas, progress: Float) {
        paint.shader = null
        if (previous == null || progress >= 1f) {
            canvas.drawBitmap(target, null, bounds, paint)
            return
        }
        // Нижняя заливка всегда непрозрачна. Маска применяется только к новой,
        // без полноэкранного промежуточного слоя или обработки фото на каждом кадре.
        canvas.drawBitmap(previous, null, bounds, paint)
        if (progress <= 0f) return
        for (i in colors.indices) {
            val alpha = LightMotion.alpha(progress, i.toFloat() / colors.lastIndex)
            colors[i] = (255 * alpha).roundToInt() shl 24
        }
        val mask = RadialGradient(x, y, radius, colors, null, Shader.TileMode.CLAMP)
        paint.shader = ComposeShader(light, mask, PorterDuff.Mode.DST_IN)
        canvas.drawRect(bounds, paint)
    }

    fun current(progress: Float): Bitmap = when {
        previous == null || progress >= 1f -> target
        progress <= 0f -> previous
        else -> createBitmap(target.width, target.height).also {
            draw(Canvas(it), progress)
        }
    }
}

@Composable
internal fun LightTransition(gradient: ImageBitmap, immediate: Boolean = false) {
    val target = gradient.asAndroidBitmap()
    var frame by remember { mutableStateOf(LightFrame(target)) }
    val progress = remember { Animatable(1f) }
    LaunchedEffect(target) {
        if (target === frame.target) return@LaunchedEffect
        if (immediate) {
            progress.snapTo(1f)
            frame = LightFrame(target)
            return@LaunchedEffect
        }
        val previous = frame.current(progress.value)
        progress.snapTo(0f)
        frame = LightFrame(target, previous)
        progress.animateTo(1f, tween(LightMotion.DURATION_MS, delayMillis = 75, easing = LinearEasing))
    }
    androidx.compose.foundation.Canvas(Modifier.fillMaxSize()) {
        drawIntoCanvas { canvas ->
            canvas.nativeCanvas.withScale(size.width / target.width, size.height / target.height) {
                frame.draw(this, progress.value)
            }
        }
    }
}
