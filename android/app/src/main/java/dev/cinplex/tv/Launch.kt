package dev.cinplex.tv

import android.graphics.BitmapFactory
import android.util.Log
import androidx.activity.compose.BackHandler
import androidx.compose.animation.core.CubicBezierEasing
import androidx.compose.foundation.Canvas
import androidx.compose.foundation.Image
import androidx.compose.foundation.background
import androidx.compose.foundation.layout.Box
import androidx.compose.foundation.layout.BoxWithConstraints
import androidx.compose.foundation.layout.fillMaxSize
import androidx.compose.runtime.Composable
import androidx.compose.runtime.CompositionLocalProvider
import androidx.compose.runtime.LaunchedEffect
import androidx.compose.runtime.getValue
import androidx.compose.runtime.mutableFloatStateOf
import androidx.compose.runtime.mutableStateOf
import androidx.compose.runtime.remember
import androidx.compose.runtime.setValue
import androidx.compose.runtime.staticCompositionLocalOf
import androidx.compose.runtime.withFrameNanos
import androidx.compose.ui.Modifier
import androidx.compose.ui.geometry.Offset
import androidx.compose.ui.graphics.Brush
import androidx.compose.ui.graphics.Color
import androidx.compose.ui.graphics.ImageBitmap
import androidx.compose.ui.graphics.PathFillType
import androidx.compose.ui.graphics.StrokeCap
import androidx.compose.ui.graphics.asImageBitmap
import androidx.compose.ui.graphics.drawscope.Stroke
import androidx.compose.ui.graphics.drawscope.clipRect
import androidx.compose.ui.graphics.drawscope.scale
import androidx.compose.ui.graphics.drawscope.translate
import androidx.compose.ui.graphics.graphicsLayer
import androidx.compose.ui.graphics.vector.PathParser
import androidx.compose.ui.input.key.onPreviewKeyEvent
import androidx.compose.ui.layout.ContentScale
import androidx.compose.ui.platform.LocalContext
import androidx.compose.ui.platform.LocalDensity
import androidx.compose.ui.platform.LocalResources
import androidx.compose.ui.platform.LocalWindowInfo
import androidx.compose.ui.unit.Density
import java.io.IOException
import kotlinx.coroutines.Dispatchers
import kotlinx.coroutines.withContext

// Задерживаем только раскрытый знак. Нажатие и переезд всегда идут целиком.
internal class LaunchSequence {
    private var exitAt: Long? = null
    var timedOut = false
        private set

    fun frame(elapsed: Long, ready: Boolean): Long {
        if (ready && elapsed <= PRESS) exitAt = PRESS
        if (elapsed < PRESS) return elapsed
        if (exitAt == null) {
            if (!ready && elapsed < LIMIT) return PRESS
            timedOut = !ready
            exitAt = elapsed
        }
        return (PRESS + elapsed - checkNotNull(exitAt)).coerceAtMost(END)
    }

    companion object {
        const val REVEAL = 1238L
        const val PRESS = 1795L
        const val LIMIT = 3800L
        const val END = 2465L
    }
}

// Отмечаем подготовку элементов экрана или подстановку текста при ошибке.
// В окно 960×540 попадают два ряда по шесть полных обложек и край седьмой.
internal class LaunchState {
    val startedAt = System.nanoTime()
    var destinationReady = false
    var titleReady = false
    var backgroundReady = false
    var coversNeeded: Int? = null
    val covers = mutableSetOf<Pair<Shelf, Int>>()
    val ready get() = destinationReady || (titleReady && backgroundReady && covers.size == coversNeeded)
    var expired by mutableStateOf(false)
    var time by mutableFloatStateOf(0f)

    fun progress(start: Float, duration: Float, curve: CubicBezierEasing = smooth) =
        curve.transform(((time - start) / duration).coerceIn(0f, 1f))
}

internal val LocalLaunch = staticCompositionLocalOf<LaunchState?> { null }
private val smooth = CubicBezierEasing(.3f, 0f, .2f, 1f)
private val reveal = CubicBezierEasing(.24f, .02f, .14f, 1f)
private val fly = CubicBezierEasing(.55f, .02f, .17f, 1f)

@Composable
internal fun TvLayout(content: @Composable () -> Unit) {
    BoxWithConstraints(Modifier.fillMaxSize().background(Night)) {
        val scale = minOf(constraints.maxWidth / 960f, constraints.maxHeight / 540f)
        CompositionLocalProvider(LocalDensity provides Density(scale), content = content)
    }
}

@Composable
internal fun Launch(cold: Boolean, content: @Composable () -> Unit) {
    var intro by remember { mutableStateOf(if (cold) LaunchState() else null) }
    val start = intro
    Box(Modifier.fillMaxSize().background(Night).onPreviewKeyEvent { intro != null }) {
        CompositionLocalProvider(LocalLaunch provides start, content = content)
        if (start != null) {
            BackHandler { }
            Intro(start) { intro = null }
        }
    }
}

@Composable
internal fun PosterWall(name: String, modifier: Modifier = Modifier, prepared: () -> Unit) {
    val context = LocalContext.current
    val window = LocalWindowInfo.current.containerSize
    var image by remember(name, window) { mutableStateOf<ImageBitmap?>(null) }
    LaunchedEffect(name, window) {
        image = withContext(Dispatchers.IO) {
            val options = BitmapFactory.Options().apply {
                inSampleSize = if (window.width in 1..1920 && window.height in 1..1080) 2 else 1
            }
            try {
                context.assets.open("$name.jpg").use {
                    BitmapFactory.decodeStream(it, null, options)?.apply { prepareToDraw() }?.asImageBitmap()
                }
            } catch (_: IOException) {
                null
            }
        }
        prepared()
    }
    Box(modifier.fillMaxSize().background(Night)) {
        image?.let { Image(it, null, Modifier.fillMaxSize(), contentScale = ContentScale.Crop) }
    }
}

@Composable
private fun Intro(start: LaunchState, finish: () -> Unit) {
    var prepared by remember { mutableStateOf(false) }
    PosterWall("Start", Modifier.graphicsLayer { alpha = 1f - start.progress(1965f, 500f) }) { prepared = true }
    if (!prepared) return
    LaunchedEffect(start) {
        val sequence = LaunchSequence()
        val begin = withFrameNanos { it }
        var readyAt: Long? = null
        do {
            val elapsed = withFrameNanos { (it - begin) / 1_000_000 }
            if (readyAt == null && start.ready) readyAt = elapsed
            start.time = sequence.frame(elapsed, start.ready).toFloat()
            start.expired = sequence.timedOut
        } while (start.time < LaunchSequence.END)
        val duration = (System.nanoTime() - begin) / 1_000_000
        val wall = (begin - start.startedAt) / 1_000_000
        Log.i("CinplexStart", "wallMs=$wall readyMs=$readyAt timeout=${start.expired} animationMs=$duration")
        finish()
    }
    val resources = LocalResources.current
    val arc = remember { PathParser().parsePathString(resources.getString(R.string.brand_arc)).toPath() }
    val triangle = remember { PathParser().parsePathString(resources.getString(R.string.brand_triangle)).toPath() }
    val letters = remember {
        PathParser().parsePathString(resources.getString(R.string.brand_letters)).toPath().apply {
            fillType = PathFillType.EvenOdd
        }
    }
    val brush = remember {
        Brush.linearGradient(
            listOf(Color(0xFFC5AFFF), Color(0xFF8354FF)),
            Offset(3.2523f, 3f),
            Offset(27.7735f, 34.6795f)
        )
    }
    Canvas(Modifier.fillMaxSize()) {
        val appear = start.progress(0f, 191.4f, reveal)
        val word = start.progress(LaunchSequence.REVEAL.toFloat(), 422f, reveal)
        val press = start.progress(LaunchSequence.PRESS.toFloat(), 220f)
        val move = start.progress(1970f, 490f, fly)
        val push = (press / .44f).coerceAtMost(1f)
        val bounce = ((press - .44f) / .39f).coerceIn(0f, 1f)
        val settle = ((press - .83f) / .17f).coerceIn(0f, 1f)
        val playScale = 1f - .28f * push + .335f * bounce - .055f * settle
        // Геометрия макета 1280×720 в координатах общей шапки 960×540.
        val grow = .79f + .21f * appear
        val width = (318f * grow * (1f - move) + 89f * move)
        val x = (321f + 132f * (1f - word) + 27f * (1f - grow)) * (1f - move) + 52f * move
        val y = 270f - 241f * move - width * 10.75f / 126.3874f
        scale(size.width / 960f, size.height / 540f, Offset.Zero) {
            translate(x, y) {
                scale(width / 126.3874f, Offset.Zero) {
                    translate(-16.8063f, -34.25f) {
                        translate(16.674f, 34.25f) {
                            scale(.5375f, Offset.Zero) {
                                drawPath(arc, brush, appear, style = Stroke(5.5f, cap = StrokeCap.Round))
                            }
                        }
                        scale(playScale, Offset(29.43755f, 45f)) {
                            drawPath(triangle, Color(0xFFFAF8FF), appear * (1f - .22f * (push - bounce)))
                        }
                        if (word > 0f) {
                            translate(-4f * (1f - word)) {
                                clipRect(42.93f, 34f, 42.93f + 100f * word, 56f) {
                                    drawPath(letters, Color.White)
                                }
                            }
                        }
                    }
                }
            }
        }
    }
}
