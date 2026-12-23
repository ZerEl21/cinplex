package dev.cinplex.tv

import android.content.res.Resources
import android.graphics.Bitmap
import android.graphics.BitmapFactory
import android.graphics.BitmapShader
import android.graphics.Color as Pixel
import android.graphics.Matrix
import android.graphics.PorterDuff
import android.graphics.PorterDuffXfermode
import android.graphics.Shader
import android.util.LruCache
import androidx.compose.animation.core.Animatable
import androidx.compose.animation.core.tween
import androidx.compose.foundation.Image
import androidx.compose.foundation.background
import androidx.compose.foundation.layout.Box
import androidx.compose.foundation.layout.fillMaxHeight
import androidx.compose.foundation.layout.fillMaxSize
import androidx.compose.foundation.layout.fillMaxWidth
import androidx.compose.runtime.Composable
import androidx.compose.runtime.DisposableEffect
import androidx.compose.runtime.LaunchedEffect
import androidx.compose.runtime.getValue
import androidx.compose.runtime.mutableStateOf
import androidx.compose.runtime.remember
import androidx.compose.runtime.rememberCoroutineScope
import androidx.compose.runtime.rememberUpdatedState
import androidx.compose.runtime.setValue
import androidx.compose.runtime.snapshotFlow
import androidx.compose.ui.Alignment
import androidx.compose.ui.Modifier
import androidx.compose.ui.geometry.Offset
import androidx.compose.ui.geometry.Size
import androidx.compose.ui.graphics.Brush
import androidx.compose.ui.graphics.Canvas
import androidx.compose.ui.graphics.Color
import androidx.compose.ui.graphics.CompositingStrategy
import androidx.compose.ui.graphics.ImageBitmap
import androidx.compose.ui.graphics.Paint
import androidx.compose.ui.graphics.asImageBitmap
import androidx.compose.ui.graphics.graphicsLayer
import androidx.compose.ui.graphics.lerp
import androidx.compose.ui.layout.ContentScale
import androidx.compose.ui.platform.LocalResources
import androidx.compose.ui.unit.IntSize
import androidx.core.graphics.get
import java.io.IOException
import kotlin.math.abs
import kotlinx.coroutines.Dispatchers
import kotlinx.coroutines.Job
import kotlinx.coroutines.async
import kotlinx.coroutines.coroutineScope
import kotlinx.coroutines.delay
import kotlinx.coroutines.ensureActive
import kotlinx.coroutines.flow.collectLatest
import kotlinx.coroutines.flow.first
import kotlinx.coroutines.job
import kotlinx.coroutines.launch
import kotlinx.coroutines.sync.Mutex
import kotlinx.coroutines.sync.Semaphore
import kotlinx.coroutines.sync.withLock
import kotlinx.coroutines.withContext

internal val Night = Color(0xFF100F1B)
internal val Lilac = Color(0xFFCBB6FF)
internal val ProgressColor = Color(0xFF9961FF)

internal enum class MenuScene(val drawable: Int) { ARCHIVE(R.drawable.archive), LENS(R.drawable.lens) }

internal enum class ArtKind { COVER, BACKDROP, LOGO, STILL }

internal data class Tones(val main: Color, val accent: Color? = null)

internal class Artwork(
    val image: ImageBitmap,
    val light: ImageBitmap?,
    val tones: Tones?,
    val darkLogo: Boolean,
    val bytes: Int
)

// Фото занимает ¾ окна. Уменьшаем оригинал при чтении, только если после
// обрезки хватает пикселей по обеим осям. Ограничение памяти имеет приоритет.
internal fun photoSample(width: Int, height: Int, window: IntSize, maxPixels: Int): Int {
    var sample = 1
    while (width.toLong() * height / sample / sample > maxPixels) sample *= 2
    if (window.width > 0 && window.height > 0) {
        while (width / (2 * sample) >= window.width * .75f && height / (2 * sample) >= window.height * .75f) {
            sample *= 2
        }
    }
    return sample
}

// Оба места могут занимать афиши. У самого семафора ждёт не больше
// одной следующей афиши, поэтому фон не встаёт в хвост всех трёх рядов.
internal class ArtworkQueue {
    private val slots = Semaphore(2)
    private val tiles = Mutex()
    private val pending = mutableSetOf<Job>()
    private val locks = mutableMapOf<Pair<String, ArtKind>, Mutex>()

    fun cancelAll() {
        pending.toList().forEach { it.cancel() }
    }

    // Включаем в отмену и тех, кто ждёт тот же адрес. Все изменения очереди
    // и кеша происходят в потоке интерфейса, сеть и декодирование — в IO.
    suspend fun <T> read(kind: ArtKind, url: String, cached: () -> T? = { null }, block: suspend () -> T): T =
        coroutineScope {
            val job = coroutineContext.job
            pending.add(job)
            val key = url to kind
            val lock = locks.getOrPut(key) { Mutex() }
            try {
                lock.withLock {
                    cached()?.let { return@withLock it }
                    if (kind == ArtKind.BACKDROP) slots.acquire() else tiles.withLock { slots.acquire() }
                    try {
                        block()
                    } finally {
                        slots.release()
                    }
                }
            } finally {
                if (!lock.isLocked) locks.remove(key)
                pending.remove(job)
            }
        }
}

// Кеш живёт только в пределах одного подключения. Размер ограничен байтами.
internal class ArtworkStore(private val fetch: suspend (String) -> ByteArray, private val window: IntSize) {
    private val budget = ArtworkBudget(Runtime.getRuntime().maxMemory())

    // Снимок 4K занимает почти 32 МиБ. Смена фотографии не должна
    // вытеснять все видимые афиши, кадры серий и логотипы из памяти.
    private fun pool(bytes: Int) = object : LruCache<Pair<String, ArtKind>, Artwork>(bytes) {
        override fun sizeOf(key: Pair<String, ArtKind>, value: Artwork) = value.bytes
    }

    private val photos = pool(budget.photos)
    private val tiles = pool(budget.tiles)
    private fun pool(kind: ArtKind) = if (kind == ArtKind.BACKDROP) photos else tiles

    private val queue = ArtworkQueue()

    fun clear() {
        queue.cancelAll()
        photos.evictAll()
        tiles.evictAll()
    }

    fun cached(url: String?, kind: ArtKind) = url?.let { pool(kind).get(it to kind) }

    suspend fun menu(resources: Resources, scene: MenuScene): Artwork? =
        read("res:${scene.name}", ArtKind.BACKDROP) { resources.openRawResource(scene.drawable).use { it.readBytes() } }

    fun cachedMenu(scene: MenuScene) = cached("res:${scene.name}", ArtKind.BACKDROP)

    suspend fun load(url: String?, kind: ArtKind): Artwork? {
        if (url == null) return null
        return read(url, kind) { fetch(url) }
    }

    private suspend fun read(url: String, kind: ArtKind, source: suspend () -> ByteArray): Artwork? =
        queue.read(kind, url, {
            cached(url, kind)
        }) {
            try {
                withContext(Dispatchers.IO) {
                    val bytes = source()
                    ensureActive()
                    decode(bytes, kind)
                }?.also { pool(kind).put(url to kind, it) }
            } catch (_: IOException) {
                null
            }
        }

    private fun decode(bytes: ByteArray, kind: ArtKind): Artwork? {
        val options = BitmapFactory.Options().apply { inJustDecodeBounds = true }
        BitmapFactory.decodeByteArray(bytes, 0, bytes.size, options)
        if (options.outWidth !in 1..16384 || options.outHeight !in 1..16384) return null
        val maxPixels = when (kind) {
            ArtKind.COVER -> 480 * 720
            ArtKind.STILL -> 960 * 540
            ArtKind.LOGO -> 1280 * 560
            ArtKind.BACKDROP -> budget.maxPhotoPixels
        }
        options.inJustDecodeBounds = false
        options.inMutable = kind == ArtKind.BACKDROP
        val screen = if (kind == ArtKind.BACKDROP) window else IntSize.Zero
        options.inSampleSize = photoSample(options.outWidth, options.outHeight, screen, maxPixels)
        val bitmap = BitmapFactory.decodeByteArray(bytes, 0, bytes.size, options) ?: return null
        val light = if (kind == ArtKind.BACKDROP) {
            val pixels = BackdropLight.render(bitmap.width, bitmap.height, bitmap::getPixel)
            featherPhoto(bitmap)
            bitmap.prepareToDraw()
            Bitmap.createBitmap(pixels, BackdropLight.WIDTH, BackdropLight.HEIGHT, Bitmap.Config.ARGB_8888)
        } else {
            null
        }
        val sample = if (kind == ArtKind.COVER || kind == ArtKind.LOGO) palette(bitmap) else null
        return Artwork(
            bitmap.asImageBitmap(),
            light?.asImageBitmap(),
            sample?.first,
            kind == ArtKind.LOGO && sample?.second == true,
            bitmap.allocationByteCount + (light?.allocationByteCount ?: 0)
        )
    }
}

// Приглушённые нейтральные пиксели и чёрные поля мало говорят о цвете фильма.
// Выбираем часто встречающийся насыщенный тон, отдельно проверяем чёрный логотип.
private fun palette(bitmap: Bitmap): Pair<Tones, Boolean> {
    val weights = FloatArray(24)
    val hsv = FloatArray(3)
    var opaque = 0
    var dark = 0
    for (y in 0 until bitmap.height step maxOf(1, bitmap.height / 40)) {
        for (x in 0 until bitmap.width step maxOf(1, bitmap.width / 60)) {
            val pixel = bitmap[x, y]
            if (Pixel.alpha(pixel) < 100) continue
            Pixel.colorToHSV(pixel, hsv)
            opaque++
            if (hsv[2] < .35f && hsv[1] * hsv[2] < .08f) dark++
            if (hsv[2] > .14f && hsv[1] > .18f) {
                val bin = ((hsv[0] + 7.5f) / 15).toInt() % weights.size
                weights[bin] += hsv[1] * hsv[1] * (.4f + hsv[2])
            }
        }
    }
    return artworkTones(weights, opaque) to (opaque > 0 && dark > opaque * .94f)
}

internal fun artworkTones(weights: FloatArray, samples: Int): Tones {
    val best = weights.indices.maxBy { weights[it] }
    if (samples == 0 || weights[best] < samples * .003f) return Tones(Color(0xFF36394C))
    // Учитываем замыкание цветового круга. Второй оттенок должен быть заметен
    // на самой картинке и отличаться от основного минимум на 45 градусов.
    val second = weights.indices.filter {
        abs(it - best) in 3..weights.size - 3 && weights[it] >= weights[best] * .08f
    }.maxByOrNull { weights[it] }
    return Tones(Color.hsv(best * 15f, .78f, .46f), second?.let { Color.hsv(it * 15f, .70f, .54f) })
}

internal data class Picture(val art: Artwork?, val loading: Boolean)

@Composable
internal fun ArtworkStore.picture(url: String?, kind: ArtKind): Picture {
    var result by remember(this, url, kind) {
        val art = cached(url, kind)
        mutableStateOf(Picture(art, url != null && art == null))
    }
    LaunchedEffect(this, url, kind) {
        if (result.loading) result = Picture(load(url, kind), false)
    }
    return result
}

private data class Scene(val key: BackgroundKey? = null, val art: Artwork? = null, val tones: Tones? = null)

private val edges by lazy {
    Bitmap.createBitmap(
        BackdropLight.photoMask(),
        BackdropLight.PHOTO_WIDTH,
        BackdropLight.PHOTO_HEIGHT,
        Bitmap.Config.ARGB_8888
    )
}

// Маску применяем один раз к декодированной копии в рабочем потоке.
// Тогда для каждого кадра перехода не нужен отдельный буфер размером с фото.
private fun featherPhoto(bitmap: Bitmap) {
    val scale = minOf(bitmap.width.toFloat() / edges.width, bitmap.height.toFloat() / edges.height)
    val matrix = Matrix().apply {
        setScale(scale, scale)
        postTranslate((bitmap.width - scale * edges.width) / 2, (bitmap.height - scale * edges.height) / 2)
    }
    val paint = android.graphics.Paint(android.graphics.Paint.FILTER_BITMAP_FLAG).apply {
        shader = BitmapShader(edges, Shader.TileMode.CLAMP, Shader.TileMode.CLAMP).apply { setLocalMatrix(matrix) }
        xfermode = PorterDuffXfermode(PorterDuff.Mode.DST_IN)
    }
    bitmap.setHasAlpha(true)
    android.graphics.Canvas(bitmap).drawPaint(paint)
}

@Composable
internal fun Backdrop(store: ArtworkStore, header: HeaderInfo) {
    val intro = LocalLaunch.current
    val resources = LocalResources.current
    val scope = rememberCoroutineScope()
    val requests = remember(store) {
        BackdropRequests(scope, { store.cached(it, ArtKind.BACKDROP) }, { store.load(it, ArtKind.BACKDROP) })
    }
    DisposableEffect(requests) { onDispose { requests.cancel() } }
    var scene by remember(store) {
        val cached = header.scene?.let { store.cachedMenu(it) }
        mutableStateOf(if (cached != null) Scene(header.background, cached) else Scene())
    }
    val opacity = remember(store) { Animatable(if (scene.art == null) 0f else 1f) }
    val key = header.background
    LaunchedEffect(store, key) {
        requests.focus(key?.photo)
        if (key == scene.key) {
            // Вход в фильм, тот же фон у сезонов или быстрый возврат назад.
            if (scene.art != null) opacity.animateTo(1f, tween(160))
            return@LaunchedEffect
        }

        // При следующем нажатии отменяется и ожидание, и показ опоздавшего ответа.
        // В ожидании сведений о карточке оставляем только цвет предыдущей сцены.
        val hide = launch {
            if (opacity.value > 0f) opacity.animateTo(0f, tween(140))
        }
        if (key == null) return@LaunchedEffect
        val next = async {
            val art = key.scene?.let { store.menu(resources, it) }
                ?: key.photo?.let { requests.selected(it, settle = scene.key != null) }
            val tones = if (art == null) store.load(header.poster, ArtKind.COVER)?.tones else null
            Scene(key, art, tones)
        }
        hide.join()
        scene = next.await()
        if (intro != null && !intro.expired) {
            opacity.snapTo(1f)
        } else if (scene.art != null) {
            opacity.animateTo(1f, tween(240))
        }
    }

    if (intro != null && key != null && scene.key == key) {
        androidx.compose.runtime.SideEffect { intro.backgroundReady = true }
    }
    val neighbors by rememberUpdatedState(header.neighbors)
    LaunchedEffect(requests, key, intro) {
        if (key == null || intro != null) return@LaunchedEffect
        delay(150)
        snapshotFlow { scene.key }.first { it == key }
        snapshotFlow { neighbors }.collectLatest { requests.warm(it) }
    }

    val gradient = scene.art?.light ?: remember(scene.tones) { fallbackLight(scene.tones) }
    Box(Modifier.fillMaxSize()) {
        LightTransition(gradient, immediate = intro != null && !intro.expired)
        scene.art?.let { ScenePhoto(it) { opacity.value } }
    }
}

@Composable
private fun ScenePhoto(art: Artwork, opacity: () -> Float) {
    Box(Modifier.fillMaxSize(), contentAlignment = Alignment.TopEnd) {
        Image(
            art.image,
            contentDescription = null,
            modifier = Modifier.fillMaxWidth(.75f).fillMaxHeight(.75f).graphicsLayer {
                compositingStrategy = CompositingStrategy.ModulateAlpha
                alpha = opacity()
            },
            contentScale = ContentScale.Crop
        )
    }
}

@Composable
internal fun MenuBackground(store: ArtworkStore, scene: MenuScene, shade: Color) {
    val resources = LocalResources.current
    var art by remember(scene, store) { mutableStateOf(store.cachedMenu(scene)) }
    LaunchedEffect(scene, store) { if (art == null) art = store.menu(resources, scene) }
    art?.let {
        Image(checkNotNull(it.light), null, Modifier.fillMaxSize(), contentScale = ContentScale.FillBounds)
        ScenePhoto(it) { 1f }
        Box(Modifier.fillMaxSize().background(shade))
    }
}

// Резервный фон для карточек без фотографии и пунктов меню.
private fun fallbackLight(poster: Tones?): ImageBitmap {
    val tone = poster?.main ?: Color(0xFF413862)
    val mask = ImageBitmap(320, 180)
    val w = mask.width.toFloat()
    val h = mask.height.toFloat()
    val canvas = Canvas(mask)
    val paint = Paint()
    paint.color = lerp(tone, Night, .78f)
    canvas.drawRect(0f, 0f, w, h, paint)
    fun layer(brush: Brush) {
        brush.applyTo(Size(w, h), paint, 1f)
        canvas.drawRect(0f, 0f, w, h, paint)
    }

    fun glow(color: Color, x: Float, y: Float, span: Float) = Brush.radialGradient(
        0f to color,
        .52f to color.copy(alpha = color.alpha * .52f),
        .85f to color.copy(alpha = color.alpha * .08f),
        1f to color.copy(alpha = 0f),
        center = Offset(x * w, y * h),
        radius = span * w
    )
    val accent = poster?.accent ?: tone
    layer(glow(tone.copy(alpha = .72f), -.025f, .10f, .50f))
    layer(glow(tone.copy(alpha = .87f), .18f, 1.12f, .51f))
    layer(glow(accent.copy(alpha = .94f), .96f, 1.04f, .54f))
    return mask
}
