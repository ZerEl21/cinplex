package dev.cinplex.tv

import android.os.SystemClock
import android.view.KeyEvent
import android.view.ViewConfiguration
import androidx.compose.animation.core.LinearOutSlowInEasing
import androidx.compose.animation.core.animateFloatAsState
import androidx.compose.animation.core.tween
import androidx.compose.foundation.Canvas
import androidx.compose.foundation.Image
import androidx.compose.foundation.background
import androidx.compose.foundation.basicMarquee
import androidx.compose.foundation.border
import androidx.compose.foundation.clickable
import androidx.compose.foundation.focusable
import androidx.compose.foundation.layout.Arrangement
import androidx.compose.foundation.layout.Box
import androidx.compose.foundation.layout.BoxScope
import androidx.compose.foundation.layout.Column
import androidx.compose.foundation.layout.PaddingValues
import androidx.compose.foundation.layout.Row
import androidx.compose.foundation.layout.Spacer
import androidx.compose.foundation.layout.aspectRatio
import androidx.compose.foundation.layout.fillMaxSize
import androidx.compose.foundation.layout.fillMaxWidth
import androidx.compose.foundation.layout.height
import androidx.compose.foundation.layout.padding
import androidx.compose.foundation.layout.size
import androidx.compose.foundation.layout.width
import androidx.compose.foundation.lazy.LazyRow
import androidx.compose.foundation.lazy.rememberLazyListState
import androidx.compose.foundation.shape.CircleShape
import androidx.compose.foundation.shape.RoundedCornerShape
import androidx.compose.runtime.Composable
import androidx.compose.runtime.LaunchedEffect
import androidx.compose.runtime.getValue
import androidx.compose.runtime.mutableStateOf
import androidx.compose.runtime.remember
import androidx.compose.runtime.rememberCoroutineScope
import androidx.compose.runtime.setValue
import androidx.compose.ui.Alignment
import androidx.compose.ui.Modifier
import androidx.compose.ui.draw.clip
import androidx.compose.ui.focus.FocusRequester
import androidx.compose.ui.focus.focusRequester
import androidx.compose.ui.focus.onFocusChanged
import androidx.compose.ui.geometry.Offset
import androidx.compose.ui.graphics.Color
import androidx.compose.ui.graphics.ColorFilter
import androidx.compose.ui.graphics.StrokeCap
import androidx.compose.ui.graphics.graphicsLayer
import androidx.compose.ui.input.key.onPreviewKeyEvent
import androidx.compose.ui.layout.ContentScale
import androidx.compose.ui.res.painterResource
import androidx.compose.ui.semantics.contentDescription
import androidx.compose.ui.semantics.semantics
import androidx.compose.ui.text.font.FontWeight
import androidx.compose.ui.text.style.LineBreak
import androidx.compose.ui.text.style.TextOverflow
import androidx.compose.ui.unit.dp
import androidx.compose.ui.unit.sp
import androidx.tv.material3.LocalTextStyle
import androidx.tv.material3.Text
import java.time.LocalTime
import java.time.format.DateTimeFormatter
import kotlinx.coroutines.CoroutineScope
import kotlinx.coroutines.Job
import kotlinx.coroutines.delay
import kotlinx.coroutines.launch

@Composable
internal fun Loading() {
    Box(Modifier.fillMaxSize().background(Night), contentAlignment = Alignment.Center) {
        Text("Загрузка…", color = Color.White.copy(alpha = .7f))
    }
}

@Composable
internal fun Brand(large: Boolean = false) {
    Image(
        painterResource(R.drawable.brand),
        contentDescription = "Cinplex",
        modifier = if (large) {
            Modifier.fillMaxWidth(.24f).aspectRatio(126.3874f / 21.5f)
        } else {
            Modifier.size(89.dp, 20.dp)
        },
        contentScale = ContentScale.Fit
    )
}

@Composable
internal fun TopLine() {
    Row(
        Modifier.fillMaxWidth().padding(horizontal = 52.dp, vertical = 19.dp),
        horizontalArrangement = Arrangement.SpaceBetween,
        verticalAlignment = Alignment.CenterVertically
    ) {
        if (LocalLaunch.current == null) Brand() else Spacer(Modifier.size(89.dp, 20.dp))
        var time by remember { mutableStateOf(LocalTime.now()) }
        LaunchedEffect(Unit) {
            while (true) {
                time = LocalTime.now()
                delay(1000L * (60 - time.second))
            }
        }
        Text(
            time.format(DateTimeFormatter.ofPattern("HH:mm")),
            Modifier.background(Color.Black.copy(alpha = .52f), CircleShape)
                .padding(horizontal = 7.5.dp, vertical = 3.dp),
            fontSize = 11.25.sp,
            lineHeight = 14.sp,
            fontWeight = FontWeight.Normal
        )
    }
}

@Composable
internal fun TitleBlock(title: String, art: Artwork?, facts: List<String?>, episode: String? = null) {
    Column(Modifier.width(422.dp)) {
        // Нижняя кромка названия и строка сведений совпадают на главной и в фильме.
        Box(Modifier.size(422.dp, 90.dp), contentAlignment = Alignment.BottomStart) {
            if (art != null) {
                val wide = art.image.width > 6 * art.image.height
                Image(
                    art.image,
                    title,
                    Modifier.size(if (wide) 422.dp else 356.dp, 90.dp),
                    alignment = Alignment.BottomStart,
                    contentScale = ContentScale.Fit,
                    colorFilter = if (art.darkLogo) ColorFilter.tint(Color.White) else null
                )
            } else {
                val size = when {
                    title.length > 38 -> 26
                    title.length > 20 -> 34
                    title.length > 12 -> 40
                    else -> 42
                }
                Text(
                    title,
                    fontSize = size.sp,
                    lineHeight = (size + 2).sp,
                    style = LocalTextStyle.current.copy(lineBreak = LineBreak.Heading),
                    letterSpacing = if (size < 30) (-0.4).sp else (-1).sp,
                    fontWeight = FontWeight.Bold,
                    maxLines = 2,
                    overflow = TextOverflow.Ellipsis
                )
            }
        }
        if (episode != null) {
            Spacer(Modifier.height(8.dp))
            Text(
                episode,
                fontSize = 22.sp,
                lineHeight = 25.sp,
                fontWeight = FontWeight.Medium,
                maxLines = 2,
                overflow = TextOverflow.Ellipsis
            )
        }
        val line = facts.filterNotNull().joinToString("   ·   ")
        if (line.isNotEmpty()) {
            Spacer(Modifier.height(if (episode == null) 10.dp else 6.dp))
            Text(
                line,
                color = Color.White.copy(alpha = .87f),
                fontSize = 16.sp,
                fontWeight = FontWeight.Normal,
                maxLines = 1,
                overflow = TextOverflow.Ellipsis
            )
        }
    }
}

@Composable
internal fun LibraryButton(label: String, value: String, modifier: Modifier = Modifier, action: () -> Unit) {
    var focused by remember { mutableStateOf(false) }
    val ink = if (focused) Night else Color.White
    Row(
        modifier.fillMaxWidth().height(46.dp).clip(RoundedCornerShape(9.dp))
            .background(if (focused) Color.White else Color.White.copy(alpha = .09f))
            .onFocusChanged { focused = it.isFocused }
            .clickable(onClick = action).padding(horizontal = 18.dp),
        verticalAlignment = Alignment.CenterVertically,
        horizontalArrangement = Arrangement.spacedBy(14.dp)
    ) {
        Text(
            label,
            Modifier.weight(1f).then(
                if (focused) Modifier.basicMarquee(initialDelayMillis = 1800, velocity = 34.dp) else Modifier
            ),
            color = ink,
            fontSize = 16.sp,
            fontWeight = FontWeight.Medium,
            maxLines = 1,
            overflow = TextOverflow.Ellipsis
        )
        if (value.isNotEmpty()) Text(value, color = ink.copy(alpha = .8f), fontSize = 15.sp)
    }
}

internal val KeyEvent.isSelectKey get() = keyCode == KeyEvent.KEYCODE_DPAD_CENTER ||
    keyCode == KeyEvent.KEYCODE_ENTER || keyCode == KeyEvent.KEYCODE_NUMPAD_ENTER

// Долгое ОК срабатывает по таймеру даже без повторов с пульта.
// Отпускание после него или после смены экрана не должно запустить видео.
internal class SelectPress(private val scope: CoroutineScope, private val timeout: Long) {
    private var start: Long? = null
    private var timer: Job? = null

    fun down(time: Long, elapsed: Long, hold: (() -> Unit)?) {
        cancel()
        start = time
        if (hold == null) return
        timer = scope.launch {
            delay(timeout - elapsed)
            if (start == time) {
                start = null
                hold()
            }
        }
    }

    fun up(time: Long, elapsed: Long, select: () -> Unit, hold: (() -> Unit)?) {
        if (start != time) return
        cancel()
        if (hold != null && elapsed >= timeout) hold() else select()
    }

    fun cancel() {
        timer?.cancel()
        timer = null
        start = null
    }
}

@Composable
internal fun Pad(
    description: String,
    move: (horizontal: Int, vertical: Int) -> Unit,
    select: () -> Unit,
    hold: (() -> Unit)? = null,
    content: @Composable BoxScope.() -> Unit
) {
    val focus = remember { FocusRequester() }
    val scope = rememberCoroutineScope()
    val press = remember { SelectPress(scope, ViewConfiguration.getLongPressTimeout().toLong()) }
    // Один фокус на экран. За границы ряда пульт не перескакивает, даже если
    // соседняя строка ещё грузится или LazyRow убрал выбранную ранее карточку.
    Box(
        Modifier.fillMaxSize().focusRequester(focus).onFocusChanged { if (!it.isFocused) press.cancel() }
            .onPreviewKeyEvent {
                val key = it.nativeKeyEvent
                val down = key.action == KeyEvent.ACTION_DOWN
                if (key.isSelectKey) {
                    when {
                        key.isCanceled -> press.cancel()
                        down && key.repeatCount == 0 ->
                            press.down(key.downTime, SystemClock.uptimeMillis() - key.downTime, hold)
                        key.action == KeyEvent.ACTION_UP ->
                            press.up(key.downTime, key.eventTime - key.downTime, select, hold)
                    }
                } else {
                    if (down) press.cancel()
                    when (key.keyCode) {
                        KeyEvent.KEYCODE_DPAD_LEFT -> if (down) move(-1, 0)
                        KeyEvent.KEYCODE_DPAD_RIGHT -> if (down) move(1, 0)
                        KeyEvent.KEYCODE_DPAD_UP -> if (down) move(0, -1)
                        KeyEvent.KEYCODE_DPAD_DOWN -> if (down) move(0, 1)
                        else -> return@onPreviewKeyEvent false
                    }
                }
                true
            }.semantics { contentDescription = description }.focusable(),
        content = content
    )
    LaunchedEffect(Unit) { focus.requestFocus() }
}

@Composable
internal fun Strip(count: Int, index: Int, modifier: Modifier, visible: Int = 6, item: @Composable (Int) -> Unit) {
    val start = (index - visible + 2).coerceIn(0, (count - visible).coerceAtLeast(0))
    val list = rememberLazyListState(start)
    LaunchedEffect(start) { list.animateScrollToItem(start) }
    LazyRow(
        modifier,
        contentPadding = PaddingValues(horizontal = 52.dp, vertical = 10.dp),
        horizontalArrangement = Arrangement.spacedBy(16.dp),
        state = list,
        userScrollEnabled = false
    ) {
        items(count) { item(it) }
    }
}

@Composable
internal fun Cover(
    store: ArtworkStore,
    url: String?,
    name: String,
    selected: Boolean,
    progress: WatchProgress? = null,
    duration: Long? = null,
    episode: String? = null,
    waiting: Boolean = false,
    launchCover: Pair<Shelf, Int>? = null
) {
    val still = episode != null
    val picture = store.picture(url, if (still) ArtKind.STILL else ArtKind.COVER)
    val start = LocalLaunch.current
    val intro = remember(name) { start }
    if (intro != null && launchCover != null && !waiting && !picture.loading) {
        androidx.compose.runtime.SideEffect { intro.covers.add(launchCover) }
    }
    val art = picture.art
    val zoom = if (still) 1.05f else 1.065f
    val emphasis by animateFloatAsState(
        if (selected) 1f else 0f,
        tween(85, easing = LinearOutSlowInEasing),
        label = "focus"
    )
    val shape = RoundedCornerShape(8.dp)
    Box(
        Modifier.size(if (still) 260.dp else 122.dp, if (still) 146.25.dp else 183.dp)
            .graphicsLayer {
                scaleX = 1f + (zoom - 1f) * emphasis
                scaleY = scaleX
            }
            .border(2.5.dp, Color.White.copy(alpha = emphasis), shape)
            .clip(shape).background(Color(0xFF2C293B))
    ) {
        if (art != null) {
            Image(art.image, name, Modifier.fillMaxSize(), contentScale = ContentScale.Crop)
        } else if ((!waiting && !picture.loading) || intro?.expired == true) {
            Text(
                name,
                Modifier.padding(10.dp).align(Alignment.CenterStart),
                fontSize = if (name.length > 38) 13.sp else 16.sp,
                fontWeight = FontWeight.SemiBold,
                maxLines = 4,
                overflow = TextOverflow.Ellipsis
            )
        }
        if (progress?.watched == true || episode != null) {
            Row(
                Modifier.align(Alignment.TopEnd)
                    .background(Color.Black.copy(alpha = .72f), RoundedCornerShape(bottomStart = 8.dp))
                    .height(22.dp).padding(horizontal = 6.dp),
                horizontalArrangement = Arrangement.spacedBy(4.dp),
                verticalAlignment = Alignment.CenterVertically
            ) {
                if (progress?.watched == true) Tick(size = 12)
                if (episode != null) Text(episode, fontSize = 12.sp, fontWeight = FontWeight.Bold)
            }
        }
        if (progress != null && !progress.watched && duration != null && duration > 0) {
            Progress(
                progress.positionMs,
                duration,
                Modifier.align(Alignment.BottomCenter).padding(horizontal = 7.dp, vertical = 4.dp)
            )
        }
    }
}

@Composable
internal fun Progress(position: Long, duration: Long, modifier: Modifier) {
    Box(modifier.fillMaxWidth().height(4.dp).clip(CircleShape).background(Color.Black.copy(alpha = .68f))) {
        Box(
            Modifier.fillMaxWidth(
                (position.toFloat() / duration).coerceIn(.01f, 1f)
            ).height(4.dp).background(ProgressColor)
        )
    }
}

@Composable
internal fun Tick(color: Color = Color.White, size: Int = 14) {
    Canvas(Modifier.size(size.dp)) {
        val u = this.size.width / 14
        drawLine(color, Offset(u, 7 * u), Offset(5 * u, 11 * u), 2.2f * u, StrokeCap.Round)
        drawLine(color, Offset(5 * u, 11 * u), Offset(13 * u, 3 * u), 2.2f * u, StrokeCap.Round)
    }
}
