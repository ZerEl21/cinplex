package dev.cinplex.tv

import androidx.compose.animation.core.Animatable
import androidx.compose.animation.core.tween
import androidx.compose.foundation.Canvas
import androidx.compose.foundation.background
import androidx.compose.foundation.layout.Arrangement
import androidx.compose.foundation.layout.BoxScope
import androidx.compose.foundation.layout.Row
import androidx.compose.foundation.layout.padding
import androidx.compose.foundation.layout.size
import androidx.compose.foundation.shape.CircleShape
import androidx.compose.runtime.Composable
import androidx.compose.runtime.LaunchedEffect
import androidx.compose.runtime.key
import androidx.compose.runtime.remember
import androidx.compose.ui.Alignment
import androidx.compose.ui.Modifier
import androidx.compose.ui.geometry.Offset
import androidx.compose.ui.graphics.Color
import androidx.compose.ui.graphics.Path
import androidx.compose.ui.graphics.Shadow
import androidx.compose.ui.graphics.StrokeCap
import androidx.compose.ui.graphics.StrokeJoin
import androidx.compose.ui.graphics.drawscope.Stroke
import androidx.compose.ui.graphics.graphicsLayer
import androidx.compose.ui.platform.LocalDensity
import androidx.compose.ui.text.TextStyle
import androidx.compose.ui.text.font.FontWeight
import androidx.compose.ui.unit.dp
import androidx.compose.ui.unit.sp
import androidx.tv.material3.Text
import kotlinx.coroutines.delay

@Composable
internal fun PlaybackFlash(playing: Boolean, modifier: Modifier) {
    val progress = remember(playing) { Animatable(0f) }
    LaunchedEffect(playing) {
        progress.animateTo(1f, tween(145))
        delay(655)
        progress.animateTo(0f, tween(200))
    }
    Canvas(
        modifier.size(66.dp).graphicsLayer {
            alpha = progress.value
            scaleX = .76f + .24f * alpha
            scaleY = scaleX
        }.background(Color(0x73000000), CircleShape)
    ) {
        val u = size.width / 66
        if (playing) {
            val triangle = Path().apply {
                moveTo(26 * u, 20 * u)
                lineTo(47 * u, 33 * u)
                lineTo(26 * u, 46 * u)
                close()
            }
            drawPath(triangle, Color.White)
        } else {
            for (x in listOf(27, 39)) {
                drawLine(Color.White, Offset(x * u, 21 * u), Offset(x * u, 45 * u), 6 * u)
            }
        }
    }
}

@Composable
internal fun BoxScope.SeekFeedback(hint: SeekHint?) {
    if (hint == null) return
    // У нажатия один импульс. Цель меняется и при удержании, и при отпускании.
    key(hint.pressTime, hint.forward) {
        val scale = remember { Animatable(.72f) }
        val opacity = remember { Animatable(0f) }
        LaunchedEffect(Unit) { opacity.animateTo(1f, tween(95)) }
        LaunchedEffect(Unit) {
            scale.animateTo(1.13f, tween(110))
            scale.animateTo(1f, tween(170))
        }
        if (hint.released) {
            LaunchedEffect(Unit) {
                delay(535)
                scale.animateTo(.83f, tween(225))
            }
            LaunchedEffect(Unit) {
                delay(595)
                opacity.animateTo(0f, tween(185))
            }
        }
        val forward = hint.forward
        // Отдельный слой у каждой части. Обе растут из своего центра, промежуток
        // оставляет место даже для трёхзначного количества минут на пике анимации.
        val pulse = Modifier.graphicsLayer {
            scaleX = scale.value
            scaleY = scale.value
        }
        val blur = with(LocalDensity.current) { 2.5.dp.toPx() }
        Row(
            Modifier.align(if (forward) Alignment.CenterEnd else Alignment.CenterStart)
                .graphicsLayer { alpha = opacity.value }
                .padding(horizontal = 38.dp, vertical = 12.dp),
            horizontalArrangement = Arrangement.spacedBy(14.dp),
            verticalAlignment = Alignment.CenterVertically
        ) {
            if (!forward) Chevron(false, pulse)
            Text(
                hint.delta,
                pulse,
                fontSize = 19.sp,
                fontWeight = FontWeight.SemiBold,
                style = TextStyle(fontFeatureSettings = "tnum", shadow = Shadow(Color.Black, blurRadius = blur))
            )
            if (forward) Chevron(true, pulse)
        }
    }
}

@Composable
private fun Chevron(forward: Boolean, modifier: Modifier) {
    Canvas(modifier.size(14.dp, 23.dp)) {
        val x = if (forward) 0f else size.width
        val path = Path().apply {
            moveTo(x, 0f)
            lineTo(size.width - x, center.y)
            lineTo(x, size.height)
        }
        fun stroke(width: Float, color: Color) {
            drawPath(path, color, style = Stroke(width.dp.toPx(), cap = StrokeCap.Round, join = StrokeJoin.Round))
        }
        stroke(6.5f, Color(0x29000000))
        stroke(4.5f, Color(0x66000000))
        stroke(2.4f, Color.White)
    }
}
