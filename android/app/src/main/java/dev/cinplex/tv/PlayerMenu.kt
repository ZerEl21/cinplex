package dev.cinplex.tv

import androidx.compose.animation.core.Animatable
import androidx.compose.animation.core.animateFloatAsState
import androidx.compose.animation.core.tween
import androidx.compose.foundation.Canvas
import androidx.compose.foundation.background
import androidx.compose.foundation.basicMarquee
import androidx.compose.foundation.border
import androidx.compose.foundation.layout.Arrangement
import androidx.compose.foundation.layout.Box
import androidx.compose.foundation.layout.Column
import androidx.compose.foundation.layout.Row
import androidx.compose.foundation.layout.Spacer
import androidx.compose.foundation.layout.fillMaxWidth
import androidx.compose.foundation.layout.height
import androidx.compose.foundation.layout.padding
import androidx.compose.foundation.layout.size
import androidx.compose.foundation.layout.width
import androidx.compose.foundation.lazy.LazyColumn
import androidx.compose.foundation.lazy.rememberLazyListState
import androidx.compose.foundation.shape.CircleShape
import androidx.compose.foundation.shape.RoundedCornerShape
import androidx.compose.runtime.Composable
import androidx.compose.runtime.LaunchedEffect
import androidx.compose.runtime.getValue
import androidx.compose.runtime.remember
import androidx.compose.ui.Alignment
import androidx.compose.ui.Modifier
import androidx.compose.ui.draw.clip
import androidx.compose.ui.geometry.CornerRadius
import androidx.compose.ui.geometry.Offset
import androidx.compose.ui.geometry.Size
import androidx.compose.ui.graphics.Color
import androidx.compose.ui.graphics.Path
import androidx.compose.ui.graphics.StrokeCap
import androidx.compose.ui.graphics.TransformOrigin
import androidx.compose.ui.graphics.drawscope.Stroke
import androidx.compose.ui.graphics.graphicsLayer
import androidx.compose.ui.semantics.contentDescription
import androidx.compose.ui.semantics.semantics
import androidx.compose.ui.text.font.FontWeight
import androidx.compose.ui.text.style.TextOverflow
import androidx.compose.ui.unit.dp
import androidx.compose.ui.unit.sp
import androidx.tv.material3.Text

@Composable
internal fun HudActions(buttons: List<HudButton>, focused: HudButton?, showTitle: Boolean) {
    Row(horizontalArrangement = Arrangement.spacedBy(10.dp), verticalAlignment = Alignment.CenterVertically) {
        if (focused != null && showTitle) {
            Text(focused.title, Modifier.padding(end = 4.dp), fontSize = 12.sp, fontWeight = FontWeight.Medium)
        }
        buttons.forEach { action ->
            val selected = action == focused
            val scale by animateFloatAsState(if (selected) 1f else .9f, tween(145), label = "button")
            val ink = if (selected) Night else Color.White
            Box(
                Modifier.size(39.dp).semantics { contentDescription = action.title }
                    .graphicsLayer {
                        scaleX = scale
                        scaleY = scale
                    }
                    .background(if (selected) Color.White else Color.Transparent, CircleShape),
                contentAlignment = Alignment.Center
            ) {
                if (action == HudButton.HDR) {
                    Text("HDR", color = ink, fontSize = 11.sp, fontWeight = FontWeight.Bold)
                } else {
                    HudIcon(action, ink)
                }
            }
        }
    }
}

@Composable
private fun HudIcon(button: HudButton, ink: Color) {
    Canvas(Modifier.size(22.dp)) {
        val u = size.width / 24
        val outline = Stroke(1.9f * u, cap = StrokeCap.Round)
        fun line(x: Float, y: Float, endX: Float, endY: Float) {
            drawLine(ink, Offset(x * u, y * u), Offset(endX * u, endY * u), 1.9f * u, StrokeCap.Round)
        }
        when (button) {
            HudButton.SUBTITLES -> {
                drawRoundRect(ink, Offset(2 * u, 4 * u), Size(20 * u, 16 * u), CornerRadius(2.6f * u), style = outline)
                line(6f, 11.5f, 9f, 11.5f)
                line(12.5f, 11.5f, 18f, 11.5f)
                line(6f, 15.5f, 18f, 15.5f)
            }
            HudButton.AUDIO -> {
                drawPath(
                    Path().apply {
                        moveTo(2 * u, 9 * u)
                        lineTo(6 * u, 9 * u)
                        lineTo(12 * u, 4 * u)
                        lineTo(12 * u, 20 * u)
                        lineTo(6 * u, 15 * u)
                        lineTo(2 * u, 15 * u)
                        close()
                    },
                    ink
                )
                for (radius in listOf(4.5f, 8.5f)) {
                    val r = radius * u
                    drawArc(ink, -47f, 94f, false, Offset(13 * u - r, 12 * u - r), Size(r * 2, r * 2), style = outline)
                }
            }
            HudButton.INFO -> {
                drawCircle(ink, 9.5f * u, style = outline)
                drawCircle(ink, 1.25f * u, Offset(12 * u, 7.6f * u))
                line(12f, 11.5f, 12f, 16.8f)
            }
            HudButton.HDR -> Unit
        }
    }
}

private const val VISIBLE_OPTIONS = 6

@Composable
internal fun HudMenu(
    menu: HudButton,
    buttons: List<HudButton>,
    options: List<HudOption>,
    empty: String,
    row: Int,
    modifier: Modifier,
    diagnostics: @Composable () -> Unit
) {
    val progress = remember(menu) { Animatable(0f) }
    LaunchedEffect(menu) { progress.animateTo(1f, tween(155)) }
    val shape = RoundedCornerShape(21.dp)
    val right = 44 + (buttons.lastIndex - buttons.indexOf(menu)) * 49
    Column(
        modifier.padding(end = right.dp).width(if (menu == HudButton.INFO) 370.dp else 291.dp)
            .graphicsLayer {
                alpha = progress.value
                scaleX = .94f + .06f * alpha
                scaleY = scaleX
                transformOrigin = TransformOrigin(.92f, 1f)
            }
            .background(Color(0xE6272732), shape).border(.75.dp, Color(0x4DFFFFFF), shape)
            .clip(shape).padding(7.dp)
    ) {
        Row(
            Modifier.fillMaxWidth().padding(horizontal = 13.dp, vertical = 7.dp),
            horizontalArrangement = Arrangement.SpaceBetween,
            verticalAlignment = Alignment.CenterVertically
        ) {
            Text(menu.title, fontWeight = FontWeight.SemiBold, fontSize = 15.sp)
            if (options.size > VISIBLE_OPTIONS) {
                Text("${row + 1} / ${options.size}", fontSize = 11.sp, color = Color(0xBBFFFFFF))
            }
        }
        Spacer(Modifier.fillMaxWidth().padding(horizontal = 12.dp).height(.7.dp).background(Color(0x44FFFFFF)))
        Spacer(Modifier.height(5.dp))
        when {
            menu == HudButton.INFO -> diagnostics()
            options.isEmpty() -> Text(empty, Modifier.padding(12.dp), color = Lilac, fontSize = 13.sp)
            else -> {
                val count = minOf(VISIBLE_OPTIONS, options.size)
                val first = (row - count / 2).coerceIn(0, options.size - count)
                val scroll = rememberLazyListState(first)
                LaunchedEffect(first) { scroll.animateScrollToItem(first) }
                LazyColumn(Modifier.height((48 * count).dp), state = scroll, userScrollEnabled = false) {
                    items(options.size) { i -> TrackRow(options[i], i == row) }
                }
            }
        }
    }
}

@Composable
private fun TrackRow(item: HudOption, focused: Boolean) {
    val ink = when {
        focused -> Night
        item.selected -> Lilac
        else -> Color.White
    }
    Row(
        Modifier.fillMaxWidth().height(48.dp).padding(vertical = 1.dp)
            .background(if (focused) Color.White else Color.Transparent, CircleShape)
            .padding(horizontal = 14.dp),
        verticalAlignment = Alignment.CenterVertically,
        horizontalArrangement = Arrangement.spacedBy(8.dp)
    ) {
        Column(Modifier.weight(1f)) {
            val text = if (focused) Modifier.basicMarquee(initialDelayMillis = 850) else Modifier
            Text(
                item.title,
                text,
                color = ink,
                fontWeight = FontWeight.Medium,
                fontSize = 14.sp,
                lineHeight = 18.sp,
                maxLines = 1,
                overflow = TextOverflow.Ellipsis
            )
            if (item.caption != null) {
                Text(
                    item.caption,
                    text,
                    color = ink.copy(alpha = .8f),
                    fontSize = 10.5.sp,
                    lineHeight = 14.sp,
                    maxLines = 1,
                    overflow = TextOverflow.Ellipsis
                )
            }
        }
        if (item.selected) Tick(ink, 13)
    }
}
