package dev.cinplex.tv

import androidx.compose.animation.AnimatedVisibility
import androidx.compose.animation.core.animateFloatAsState
import androidx.compose.animation.core.tween
import androidx.compose.animation.fadeIn
import androidx.compose.animation.fadeOut
import androidx.compose.animation.slideInVertically
import androidx.compose.animation.slideOutVertically
import androidx.compose.foundation.Canvas
import androidx.compose.foundation.Image
import androidx.compose.foundation.background
import androidx.compose.foundation.border
import androidx.compose.foundation.layout.Arrangement
import androidx.compose.foundation.layout.BoxWithConstraints
import androidx.compose.foundation.layout.Column
import androidx.compose.foundation.layout.Row
import androidx.compose.foundation.layout.Spacer
import androidx.compose.foundation.layout.fillMaxSize
import androidx.compose.foundation.layout.fillMaxWidth
import androidx.compose.foundation.layout.height
import androidx.compose.foundation.layout.padding
import androidx.compose.foundation.layout.size
import androidx.compose.foundation.layout.widthIn
import androidx.compose.foundation.shape.RoundedCornerShape
import androidx.compose.runtime.Composable
import androidx.compose.runtime.CompositionLocalProvider
import androidx.compose.runtime.LaunchedEffect
import androidx.compose.runtime.getValue
import androidx.compose.runtime.mutableStateOf
import androidx.compose.runtime.remember
import androidx.compose.runtime.setValue
import androidx.compose.ui.Alignment
import androidx.compose.ui.Modifier
import androidx.compose.ui.geometry.Offset
import androidx.compose.ui.graphics.Brush
import androidx.compose.ui.graphics.Color
import androidx.compose.ui.graphics.ColorFilter
import androidx.compose.ui.graphics.StrokeCap
import androidx.compose.ui.layout.ContentScale
import androidx.compose.ui.platform.LocalDensity
import androidx.compose.ui.text.TextStyle
import androidx.compose.ui.text.font.FontWeight
import androidx.compose.ui.text.style.TextOverflow
import androidx.compose.ui.unit.Density
import androidx.compose.ui.unit.dp
import androidx.compose.ui.unit.sp
import androidx.tv.material3.LocalContentColor
import androidx.tv.material3.LocalTextStyle
import androidx.tv.material3.Text
import java.time.LocalTime
import java.time.format.DateTimeFormatter
import kotlinx.coroutines.delay

internal data class HudMedia(
    val heading: PlaybackHeading,
    val logo: Artwork?,
    val video: String,
    val audio: String?,
    val duration: Long
)

private val numbers = TextStyle(fontFeatureSettings = "tnum", fontWeight = FontWeight.Medium)
private val timeFormat = DateTimeFormatter.ofPattern("HH:mm")

@Composable
internal fun PlayerHud(
    media: HudMedia,
    controls: PlayerControls,
    buttons: List<HudButton>,
    options: List<HudOption>,
    empty: String,
    position: Long,
    hint: SeekHint?,
    showBar: Boolean,
    flash: Boolean?,
    status: String,
    diagnostics: @Composable () -> Unit
) {
    BoxWithConstraints(Modifier.fillMaxSize()) {
        val scale = minOf(constraints.maxWidth / 960f, constraints.maxHeight / 540f)
        CompositionLocalProvider(
            LocalDensity provides Density(scale),
            LocalContentColor provides Color.White,
            LocalTextStyle provides TextStyle(color = Color.White, fontSize = 14.sp, lineHeight = 18.sp)
        ) {
            val point = hint?.target ?: position
            val remaining = if (media.duration > 0) (media.duration - point).coerceAtLeast(0) else -1
            AnimatedVisibility(controls.visible, enter = fadeIn(tween(160)), exit = fadeOut(tween(200))) {
                HudHeader(media, remaining, controls.menu != null)
            }
            AnimatedVisibility(
                controls.visible || showBar,
                Modifier.align(Alignment.BottomCenter),
                enter = fadeIn(tween(125)) + slideInVertically(tween(175)) { it / 22 },
                exit = fadeOut(tween(200)) + slideOutVertically(tween(195)) { it / 22 }
            ) {
                val shade = Brush.verticalGradient(
                    0f to Color.Transparent,
                    .46f to Color(0x73000000),
                    1f to Color(0xE6000000)
                )
                Column(
                    Modifier.fillMaxWidth().height(166.dp).background(shade)
                        .padding(horizontal = 44.dp).padding(bottom = 26.dp),
                    verticalArrangement = Arrangement.Bottom,
                    horizontalAlignment = Alignment.End
                ) {
                    if (controls.visible) {
                        HudActions(buttons, controls.button, controls.menu == null)
                        Spacer(Modifier.height(9.dp))
                    }
                    Timeline(point, media.duration, remaining, controls.timeline)
                }
            }
            val menu = controls.menu
            if (menu != null) {
                HudMenu(
                    menu,
                    buttons,
                    options,
                    empty,
                    controls.row ?: 0,
                    Modifier.align(Alignment.BottomEnd).padding(bottom = 130.dp),
                    diagnostics
                )
            }
            if (flash != null) PlaybackFlash(flash, Modifier.align(Alignment.Center))
            SeekFeedback(hint)
            if (status.isNotBlank()) {
                Text(
                    status,
                    Modifier.align(Alignment.Center).background(Color(0xD91B1922), RoundedCornerShape(18.dp))
                        .padding(horizontal = 18.dp, vertical = 9.dp)
                )
            }
        }
    }
}

@Composable
private fun HudHeader(media: HudMedia, remaining: Long, compact: Boolean) {
    val shade = Brush.verticalGradient(0f to Color(0xD9000000), .48f to Color(0x80000000), 1f to Color.Transparent)
    Row(
        Modifier.fillMaxWidth().height(211.dp).background(shade).padding(horizontal = 44.dp, vertical = 30.dp),
        horizontalArrangement = Arrangement.SpaceBetween
    ) {
        val heading = media.heading
        Column(
            Modifier.widthIn(max = if (compact) 410.dp else 590.dp),
            verticalArrangement = Arrangement.spacedBy(6.dp)
        ) {
            val logo = media.logo
            if (logo != null) {
                val width = (37f * logo.image.width / logo.image.height).coerceAtMost(196f)
                Image(
                    logo.image,
                    heading.title,
                    Modifier.size(width.dp, 37.dp),
                    alignment = Alignment.CenterStart,
                    contentScale = ContentScale.Fit,
                    colorFilter = if (logo.darkLogo) ColorFilter.tint(Color.White) else null
                )
            } else {
                Text(
                    heading.title,
                    fontSize = 23.sp,
                    lineHeight = 26.sp,
                    letterSpacing = (-.4).sp,
                    fontWeight = FontWeight.Bold,
                    maxLines = 2,
                    overflow = TextOverflow.Ellipsis
                )
            }
            val facts = heading.facts(media.duration)
            if (facts.isNotBlank()) {
                Text(facts, fontSize = 13.sp, lineHeight = 16.sp, maxLines = 2, overflow = TextOverflow.Ellipsis)
            }
            Row(Modifier.padding(top = 2.dp), horizontalArrangement = Arrangement.spacedBy(6.dp)) {
                if (media.video.isNotEmpty()) HudBadge(media.video)
                media.audio?.let { HudBadge(it) }
            }
        }
        var now by remember { mutableStateOf(LocalTime.now()) }
        LaunchedEffect(Unit) {
            while (true) {
                now = LocalTime.now()
                delay(1_000)
            }
        }
        Column(horizontalAlignment = Alignment.End, verticalArrangement = Arrangement.spacedBy(1.dp)) {
            Text(now.format(timeFormat), style = numbers, fontSize = 16.sp, lineHeight = 20.sp)
            if (remaining >= 0) {
                val end = now.plusNanos(remaining * 1_000_000).format(timeFormat)
                Text("Завершится в $end", fontSize = 12.sp, color = Color(0xE6FFFFFF))
            }
        }
    }
}

@Composable
private fun HudBadge(label: String) {
    val shape = RoundedCornerShape(5.dp)
    Text(
        label,
        Modifier.background(Color(0x50000000), shape).border(.75.dp, Color(0x80FFFFFF), shape)
            .padding(horizontal = 6.dp, vertical = 3.dp),
        fontSize = 10.5.sp,
        lineHeight = 13.sp,
        fontWeight = FontWeight.Medium,
        maxLines = 1,
        overflow = TextOverflow.Ellipsis
    )
}

@Composable
private fun Timeline(point: Long, duration: Long, remaining: Long, focused: Boolean) {
    val focus by animateFloatAsState(if (focused) 1f else 0f, tween(145), label = "timeline")
    Canvas(Modifier.fillMaxWidth().height(16.dp)) {
        val y = size.height / 2
        val thickness = (4 + 1.5f * focus).dp.toPx()
        val x = if (duration > 0) size.width * (point.toFloat() / duration).coerceIn(0f, 1f) else 0f
        drawLine(Color(0x73FFFFFF), Offset(0f, y), Offset(size.width, y), thickness, StrokeCap.Round)
        if (x > 0) drawLine(ProgressColor, Offset(0f, y), Offset(x, y), thickness, StrokeCap.Round)
        if (duration > 0) {
            val radius = (4.5f + 2.5f * focus).dp.toPx()
            val handle = Offset(x, y)
            if (focus > 0) drawCircle(ProgressColor.copy(alpha = .38f * focus), radius * 1.75f, handle)
            drawCircle(Color.White, radius, handle)
        }
    }
    Row(Modifier.fillMaxWidth().padding(top = 1.dp), horizontalArrangement = Arrangement.SpaceBetween) {
        Text(hudTime(point), style = numbers, fontSize = 13.sp)
        if (focused && duration > 0) Text("‹    5 мин    ›", fontSize = 12.sp, color = Lilac)
        Text(if (remaining < 0) "—" else "−" + hudTime(remaining), style = numbers, fontSize = 13.sp)
    }
}
