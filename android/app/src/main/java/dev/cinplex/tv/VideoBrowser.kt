package dev.cinplex.tv

import androidx.compose.foundation.background
import androidx.compose.foundation.basicMarquee
import androidx.compose.foundation.layout.Arrangement
import androidx.compose.foundation.layout.Box
import androidx.compose.foundation.layout.Column
import androidx.compose.foundation.layout.Row
import androidx.compose.foundation.layout.Spacer
import androidx.compose.foundation.layout.fillMaxWidth
import androidx.compose.foundation.layout.height
import androidx.compose.foundation.layout.padding
import androidx.compose.foundation.layout.width
import androidx.compose.foundation.shape.CircleShape
import androidx.compose.runtime.Composable
import androidx.compose.runtime.LaunchedEffect
import androidx.compose.runtime.getValue
import androidx.compose.runtime.key
import androidx.compose.runtime.mutableIntStateOf
import androidx.compose.runtime.mutableStateOf
import androidx.compose.runtime.remember
import androidx.compose.runtime.setValue
import androidx.compose.ui.Alignment
import androidx.compose.ui.Modifier
import androidx.compose.ui.graphics.Color
import androidx.compose.ui.text.font.FontWeight
import androidx.compose.ui.text.style.TextOverflow
import androidx.compose.ui.unit.dp
import androidx.compose.ui.unit.sp
import androidx.tv.material3.Text

internal fun fileStart(count: Int, index: Int, visible: Int) =
    (index - visible + 3).coerceIn(0, (count - visible).coerceAtLeast(0))

@Composable
internal fun Browser(
    store: ArtworkStore?,
    folder: String?,
    rows: List<Entry>?,
    focus: Long?,
    details: Details?,
    status: String,
    select: (Entry) -> Unit,
    open: (Entry?) -> Unit
) {
    TvLayout {
        if (store != null) MenuBackground(store, MenuScene.ARCHIVE, Color(0xB80A1114))
        TopLine()
        val files = rows.orEmpty()
        var index by remember(rows) { mutableIntStateOf(files.indexOfFirst { it.id == focus }.coerceAtLeast(0)) }
        val current = files.getOrNull(index)
        LaunchedEffect(rows) { current?.let(select) }
        Pad(
            current?.name ?: status,
            move = { _, dy ->
                if (dy != 0 && files.isNotEmpty()) {
                    index = (index + dy).coerceIn(files.indices)
                    select(files[index])
                }
            },
            select = { if (rows != null) open(files.getOrNull(index)) }
        ) {
            Column(Modifier.padding(top = 70.dp, start = 44.dp, end = 44.dp)) {
                Row(
                    Modifier.fillMaxWidth().padding(horizontal = 8.dp).height(32.dp),
                    verticalAlignment = Alignment.CenterVertically,
                    horizontalArrangement = Arrangement.spacedBy(10.dp)
                ) {
                    if (folder != null) {
                        Text("Видео", fontSize = 17.sp, color = Color.White.copy(alpha = .7f))
                        Glyph(Symbol.RIGHT, 15, Color.White.copy(alpha = .7f))
                    }
                    Text(
                        folder ?: "Видео",
                        Modifier.weight(1f),
                        fontSize = 22.sp,
                        fontWeight = FontWeight.Bold,
                        maxLines = 1,
                        overflow = TextOverflow.Ellipsis
                    )
                    if (current != null) {
                        Text("${index + 1}  /  ${files.size}", color = Color.White.copy(alpha = .7f), fontSize = 14.sp)
                    }
                }
                Spacer(Modifier.height(12.dp))
                if (status.isNotEmpty()) Text(status, Modifier.padding(start = 8.dp, bottom = 8.dp), fontSize = 16.sp)
                if (current == null && rows != null) {
                    Text("ОК — обновить", Modifier.padding(start = 8.dp), color = Lilac, fontSize = 16.sp)
                }
                val visible = if (status.isEmpty()) 8 else 7
                val first = fileStart(files.size, index, visible)
                for (i in first until minOf(first + visible, files.size)) {
                    val file = files[i]
                    key(file.id) {
                        FileLine(file, i == index, details?.takeIf { it.entry == file })
                    }
                }
            }
        }
    }
}

@Composable
private fun FileLine(file: Entry, focused: Boolean, details: Details?) {
    val ink = if (focused) Night else Color.White
    val accent = ink.copy(alpha = if (focused) .9f else .75f)
    val symbol = when (file.kind) {
        Kind.FOLDER -> Symbol.FOLDER
        Kind.BLURAY -> Symbol.DISC
        else -> Symbol.FILM
    }
    Row(
        Modifier.fillMaxWidth().padding(bottom = 1.5.dp).height(47.25.dp)
            .background(if (focused) Color.White else Color.Transparent, CircleShape)
            .padding(horizontal = 16.dp),
        horizontalArrangement = Arrangement.spacedBy(10.dp),
        verticalAlignment = Alignment.CenterVertically
    ) {
        Glyph(symbol, 20, accent)
        val progress = details?.progress.takeIf { focused }
        var scroll by remember(focused, progress) { mutableStateOf(false) }
        Text(
            file.name,
            Modifier.weight(1f).then(
                if (scroll) Modifier.basicMarquee(initialDelayMillis = 1800, velocity = 34.dp) else Modifier
            ),
            color = ink, fontSize = if (focused) 15.75.sp else 16.5.sp,
            fontWeight = if (focused) FontWeight.SemiBold else FontWeight.Normal,
            maxLines = if (focused && !scroll) 2 else 1,
            lineHeight = 18.5.sp,
            overflow = TextOverflow.Ellipsis,
            onTextLayout = { if (focused && it.hasVisualOverflow) scroll = true }
        )
        when {
            file.kind == Kind.FOLDER || file.kind == Kind.BLURAY -> {
                if (file.kind == Kind.BLURAY) Text("Blu-ray", fontSize = 14.sp, color = accent)
                Glyph(Symbol.RIGHT, 16, accent)
            }
            progress?.watched == true -> {
                Tick(ink, 15)
                Text("Просмотрено", fontSize = 14.sp, color = accent)
            }
            progress != null -> {
                val duration = details?.analysis?.durationMs
                if (duration != null && duration > 0) {
                    Box(Modifier.width(68.dp).height(4.dp).background(Color(0x27271638), CircleShape)) {
                        val fraction = (progress.positionMs.toFloat() / duration).coerceIn(.01f, 1f)
                        Box(Modifier.fillMaxWidth(fraction).height(4.dp).background(ProgressColor, CircleShape))
                    }
                }
                Text("Продолжить с ${clock(progress.positionMs)}", fontSize = 14.sp, color = accent)
            }
            file.kind == Kind.CLIP -> Text("Клип", fontSize = 14.sp, color = accent)
        }
    }
}
