package dev.cinplex.tv

import androidx.compose.foundation.Canvas
import androidx.compose.foundation.background
import androidx.compose.foundation.clickable
import androidx.compose.foundation.layout.Arrangement
import androidx.compose.foundation.layout.Column
import androidx.compose.foundation.layout.Row
import androidx.compose.foundation.layout.height
import androidx.compose.foundation.layout.padding
import androidx.compose.foundation.layout.size
import androidx.compose.foundation.shape.CircleShape
import androidx.compose.runtime.Composable
import androidx.compose.runtime.getValue
import androidx.compose.runtime.mutableStateOf
import androidx.compose.runtime.remember
import androidx.compose.runtime.setValue
import androidx.compose.ui.Alignment
import androidx.compose.ui.Modifier
import androidx.compose.ui.draw.clip
import androidx.compose.ui.focus.onFocusChanged
import androidx.compose.ui.geometry.Offset
import androidx.compose.ui.graphics.Color
import androidx.compose.ui.graphics.StrokeCap
import androidx.compose.ui.graphics.StrokeJoin
import androidx.compose.ui.graphics.drawscope.Stroke
import androidx.compose.ui.graphics.drawscope.scale
import androidx.compose.ui.graphics.vector.PathParser
import androidx.compose.ui.text.font.FontWeight
import androidx.compose.ui.text.style.TextOverflow
import androidx.compose.ui.unit.dp
import androidx.compose.ui.unit.sp
import androidx.tv.material3.Text

internal enum class Symbol(val outline: String, val fill: String? = null) {
    FOLDER("M3 19V5.8C3 4.8 3.8 4 4.8 4H10l2.4 2.7h7A1.7 1.7 0 0 1 21 8.4V18c0 1.1-.9 2-2 2H5c-1.1 0-2-.9-2-2Z"),
    VIDEOS(FOLDER.outline, "m10.4 10.1 5 3.2-5 3.15Z"),
    FILM("M5 4.3h14q3 0 3 3v9.4q0 3-3 3H5q-3 0-3-3V7.3q0-3 3-3Z", "m10 8.5 5.5 3.5-5.5 3.5Z"),
    GEAR(
        "m9.7 3 .55-1.1h3.5L14.5 4l1.5.68 2.17-.88 2.42 2.44-.95 2.16.67 1.68 2.06.8v3.23l-2.15.8-.64 1.6" +
            ".89 2.13-2.47 2.33-2.12-.94-1.6.62-.75 2.2h-3.39l-.81-2.2-1.6-.62-2.08.94-2.43-2.4.9-2.13" +
            "-.68-1.63-2.03-.83v-3.32l2.1-.82.64-1.6-.93-2.2 2.42-2.4 2.14.96L9.4 4Z" +
            " M8.45 12a3.55 3.55 0 1 0 7.1 0a3.55 3.55 0 1 0 -7.1 0"
    ),
    DISC(
        "M2.5 12a9.5 9.5 0 1 0 19 0a9.5 9.5 0 1 0 -19 0M10 12a2 2 0 1 0 4 0a2 2 0 1 0 -4 0" +
            "M5.5 12A6.5 6.5 0 0 1 12 5.5M18.5 12a6.5 6.5 0 0 1-6.5 6.5"
    ),
    RIGHT("m9 5 7 7-7 7"),
    INFO("M2 12a10 10 0 1 1 20 0a10 10 0 1 1-20 0M12 11v6M12 7v.5"),
    DESKTOP("M4 3h16q2 0 2 2v10q0 2-2 2H4q-2 0-2-2V5q0-2 2-2ZM12 17v4M7.5 21h9"),
    SOUND("M3 9h4l5-4v14l-5-4H3ZM16 8a6 6 0 0 1 0 8m3-11a10 10 0 0 1 0 14"),
    BUFFER("m2 7 10-5 10 5-10 5Zm0 5 10 5 10-5M2 17l10 5 10-5"),
    WIFI("M2 8a15 15 0 0 1 20 0M5.4 12a10 10 0 0 1 13.2 0m-9.8 4a5 5 0 0 1 6.4 0M12 19.7h.1"),
    RETRY("M3 4v6h6M3.3 10a9 9 0 1 1 1.1 7")
}

@Composable
internal fun Glyph(symbol: Symbol, dpSize: Int, ink: Color = Color.White) {
    val outline = remember(symbol) { PathParser().parsePathString(symbol.outline).toPath() }
    val fill = remember(symbol) { symbol.fill?.let { PathParser().parsePathString(it).toPath() } }
    Canvas(Modifier.size(dpSize.dp)) {
        scale(size.width / 24f, Offset.Zero) {
            val stroke = Stroke(if (dpSize > 30) 1.58f else 1.75f, cap = StrokeCap.Round, join = StrokeJoin.Round)
            drawPath(outline, ink, style = stroke)
            if (fill != null) drawPath(fill, ink)
        }
    }
}

@Composable
internal fun MenuButton(
    label: String,
    modifier: Modifier = Modifier,
    icon: Symbol? = null,
    value: String = "",
    detail: String = "",
    checked: Boolean = false,
    next: Boolean = false,
    pill: Boolean = false,
    onFocus: () -> Unit = {},
    action: () -> Unit
) {
    var focused by remember { mutableStateOf(false) }
    val ink = if (focused) Night else Color.White
    val background = when {
        focused -> Color.White
        pill -> Color.White.copy(alpha = .1f)
        else -> Color.Transparent
    }
    Row(
        modifier.height(
            if (pill) {
                44.dp
            } else if (detail.isEmpty()) {
                51.dp
            } else {
                64.dp
            }
        )
            .clip(CircleShape).background(background)
            .onFocusChanged {
                focused = it.isFocused
                if (it.isFocused) onFocus()
            }
            .clickable(interactionSource = null, indication = null, onClick = action)
            .padding(horizontal = if (pill) 19.dp else 16.dp),
        horizontalArrangement = Arrangement.spacedBy(10.dp),
        verticalAlignment = Alignment.CenterVertically
    ) {
        if (icon != null) Glyph(icon, 20, ink)
        Column(if (pill) Modifier else Modifier.weight(1f)) {
            Text(
                label,
                color = ink,
                fontWeight = FontWeight.SemiBold,
                fontSize = if (pill || detail.isNotEmpty()) 16.sp else 17.sp,
                maxLines = 1,
                overflow = TextOverflow.Ellipsis
            )
            if (detail.isNotEmpty()) Text(detail, color = ink.copy(alpha = .8f), fontSize = 14.sp)
        }
        if (value.isNotEmpty()) Text(value, color = ink.copy(alpha = .8f), fontSize = 15.sp)
        if (checked) Tick(if (focused) Color(0xFF7442F4) else Lilac, 16)
        if (next) Glyph(Symbol.RIGHT, 15, ink)
    }
}
