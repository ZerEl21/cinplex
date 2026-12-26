package dev.cinplex.tv

import android.view.KeyEvent
import androidx.compose.foundation.Canvas
import androidx.compose.foundation.background
import androidx.compose.foundation.border
import androidx.compose.foundation.layout.Arrangement
import androidx.compose.foundation.layout.Box
import androidx.compose.foundation.layout.Column
import androidx.compose.foundation.layout.Row
import androidx.compose.foundation.layout.Spacer
import androidx.compose.foundation.layout.fillMaxWidth
import androidx.compose.foundation.layout.height
import androidx.compose.foundation.layout.heightIn
import androidx.compose.foundation.layout.offset
import androidx.compose.foundation.layout.padding
import androidx.compose.foundation.layout.size
import androidx.compose.foundation.layout.width
import androidx.compose.foundation.lazy.LazyColumn
import androidx.compose.foundation.lazy.itemsIndexed
import androidx.compose.foundation.shape.CircleShape
import androidx.compose.foundation.shape.RoundedCornerShape
import androidx.compose.runtime.Composable
import androidx.compose.runtime.LaunchedEffect
import androidx.compose.runtime.getValue
import androidx.compose.runtime.mutableStateOf
import androidx.compose.runtime.remember
import androidx.compose.runtime.setValue
import androidx.compose.ui.Alignment
import androidx.compose.ui.Modifier
import androidx.compose.ui.focus.FocusRequester
import androidx.compose.ui.focus.focusRequester
import androidx.compose.ui.graphics.Color
import androidx.compose.ui.graphics.Path
import androidx.compose.ui.input.key.onPreviewKeyEvent
import androidx.compose.ui.platform.LocalDensity
import androidx.compose.ui.text.TextStyle
import androidx.compose.ui.text.font.FontWeight
import androidx.compose.ui.text.rememberTextMeasurer
import androidx.compose.ui.text.style.TextOverflow
import androidx.compose.ui.unit.dp
import androidx.compose.ui.unit.sp
import androidx.compose.ui.window.Dialog
import androidx.tv.material3.Text
import java.io.IOException
import kotlinx.coroutines.Dispatchers
import kotlinx.coroutines.delay
import kotlinx.coroutines.withContext

@Composable
internal fun LibraryDetail(
    api: ClientApi,
    header: LibraryHeader,
    page: DetailPosition,
    navigate: (Destination) -> Unit,
    open: (OpenRequest) -> Unit
) {
    when (val target = page.destination) {
        is Destination.Show -> Load(read = { api.series(target.id) }) { series ->
            val info = series.visibleSeason(target)
            if (info == null) {
                Seasons(header, series, page, navigate)
            } else {
                Load(read = { api.season(target.id, info.number) }) { season ->
                    Episodes(api, header, series.card, season, page, open)
                }
            }
        }
        is Destination.Film -> Load(read = { api.movie(target.id) }) { movie ->
            Film(api, header, movie, page, open)
        }
        is Destination.File -> Load(read = { api.variant(target.variant) }) { variant ->
            val details = variant.details
            val title = CatalogTitle(target.variant, fileHeading(details.entry.name), null, null, null, 1, 0, 0)
            val choice = Choice(
                details.entry,
                variant.directoryId,
                null,
                null,
                variant.playlist,
                details.sizeBytes,
                variant.durationMs,
                null,
                false,
                details.progress
            )
            Film(api, header, Movie(Card(title, null, null), listOf(choice), emptyList()), page, open)
        }
        else -> Unit
    }
}

@Composable
private fun Seasons(header: LibraryHeader, series: Series, page: DetailPosition, navigate: (Destination) -> Unit) {
    val card = series.card
    val seasons = series.seasons
    val index = seasons.indexOfFirst { it.number == page.season }.coerceAtLeast(0)
    val season = seasons.getOrNull(index) ?: return Unavailable()
    Pad(
        "${card.title.name}, ${seasonName(season.number)}",
        move = { dx, _ -> page.season = seasons[(index + dx).coerceIn(seasons.indices)].number },
        select = {
            page.season = season.number
            navigate(Destination.Show(card.title.id, season.number))
        }
    ) {
        header.Present(
            HeaderInfo(
                card.title.name,
                listOf(card.title.year?.toString(), seasons(seasons.size)),
                card.logo,
                card.backdrop,
                season.poster ?: card.title.poster
            )
        )
        Text("Сезоны", Modifier.offset(52.dp, 219.dp), fontSize = 20.sp, fontWeight = FontWeight.Bold)
        Strip(seasons.size, index, Modifier.offset(y = 245.dp)) { i ->
            val item = seasons[i]
            Column(Modifier.width(122.dp)) {
                Cover(header.store, item.poster ?: card.title.poster, seasonName(item.number), i == index)
                Spacer(Modifier.height(12.dp))
                Text(seasonName(item.number), fontSize = 16.sp, fontWeight = FontWeight.SemiBold)
                Text(episodes(item.episodeCount), fontSize = 14.sp, color = Color.White.copy(alpha = .7f))
            }
        }
    }
}

@Composable
private fun Episodes(
    api: ClientApi,
    header: LibraryHeader,
    card: Card,
    season: Season,
    page: DetailPosition,
    open: (OpenRequest) -> Unit
) {
    val index = season.focusIndex(page.episode)
    val item = season.episodes[index]
    LaunchedEffect(season) { page.episode = item.id }
    val variants = item.variants.map(page::updated)
    val choice = variants.preferred(page.episodeCopies[item.id]) ?: return Unavailable()
    val name = item.name ?: "Серия ${item.numbers}"
    var picker by remember { mutableStateOf(false) }
    var marking by remember { mutableStateOf(false) }
    fun choose(option: Choice, mark: Boolean) {
        val id = checkNotNull(option.entry.variantId)
        page.episodeCopies[item.id] = id
        val watched = if (mark) option.progress?.watched != true else null
        open(OpenRequest(id, watched, card.playbackHeading(season.info, item)))
    }

    fun select(mark: Boolean) {
        if (page.marking) return
        page.episode = item.id
        if (variants.size > 1) {
            marking = mark
            picker = true
        } else {
            choose(choice, mark)
        }
    }
    Pad(
        "${card.title.name}, $name",
        move = { dx, _ ->
            val next = (index + dx).coerceIn(season.episodes.indices)
            if (!page.marking && next != index) page.episode = season.episodes[next].id
        },
        select = { select(false) },
        hold = { select(true) }
    ) {
        header.Present(
            HeaderInfo(
                card.title.name,
                listOf(
                    seasonName(season.info.number),
                    "Серия ${item.numbers}".takeIf { item.name != null },
                    season.info.year?.toString(),
                    durationLabel(choice.durationMs)
                ),
                card.logo,
                card.backdrop,
                season.info.poster ?: card.title.poster,
                episode = name
            )
        )
        Technical(api, choice, Modifier.offset(52.dp, 257.dp), maxRows = 2)
        Strip(season.episodes.size, index, Modifier.offset(y = 310.dp), visible = 3) { i ->
            val ep = season.episodes[i]
            val active = ep.variants.preferred(page.episodeCopies[ep.id])?.let(page::updated)
            Cover(
                header.store,
                ep.still,
                ep.name ?: "Серия ${ep.numbers}",
                i == index,
                active?.progress,
                active?.durationMs,
                episode = ep.numbers
            )
        }
        Row(Modifier.fillMaxWidth().padding(horizontal = 52.dp).offset(y = 486.dp), Arrangement.SpaceBetween) {
            val label = when {
                item.variants.size > 1 -> "Выбрать версию"
                choice.progress?.watched == true -> "Смотреть заново"
                choice.progress != null -> "Продолжить с ${clock(choice.progress.positionMs)}"
                else -> "Смотреть"
            }
            Text("ОК   ·   $label", fontSize = 14.sp)
            val hint = when {
                page.marking -> "Сохраняем…"
                variants.size > 1 -> "Удерживайте ОК для изменения отметки"
                choice.progress?.watched == true -> "Удерживайте ОК, чтобы снять отметку"
                else -> "Удерживайте ОК, чтобы отметить просмотренной"
            }
            Text(hint, color = Color.White.copy(alpha = .7f), fontSize = 14.sp)
        }
    }
    if (picker) {
        Choices(variants, choice, marking, { picker = false }) {
            picker = false
            choose(it, marking)
        }
    }
}

private enum class FilmAction { PLAY, MARK, VERSION }

@Composable
private fun Film(
    api: ClientApi,
    header: LibraryHeader,
    movie: Movie,
    page: DetailPosition,
    open: (OpenRequest) -> Unit
) {
    val card = movie.card
    val variants = movie.variants.map(page::updated)
    val choice = variants.preferred(page.variant) ?: return Unavailable()
    val progress = choice.progress
    val watched = progress?.watched == true
    val actions = listOfNotNull(
        FilmAction.PLAY,
        FilmAction.MARK,
        FilmAction.VERSION.takeIf { movie.variants.size > 1 }
    )
    var picker by remember { mutableStateOf(false) }
    val action = actions[page.action.coerceIn(actions.indices)]
    val label = when {
        watched -> "Смотреть заново"
        progress != null -> "Продолжить с ${clock(progress.positionMs)}"
        else -> "Смотреть"
    }
    val markLabel = when {
        page.marking -> "Сохраняем…"
        watched -> "Снять отметку"
        else -> "Отметить просмотренным"
    }
    Pad(
        "${card.title.name}, ${if (action == FilmAction.MARK) markLabel else label}",
        move = { dx, _ -> if (!page.marking) page.action = (page.action + dx).coerceIn(actions.indices) },
        select = {
            if (action == FilmAction.VERSION) {
                picker = true
            } else if (!page.marking) {
                page.variant = choice.entry.variantId
                val mark = if (action == FilmAction.MARK) !watched else null
                open(OpenRequest(checkNotNull(choice.entry.variantId), mark, card.playbackHeading()))
            }
        }
    ) {
        header.Present(
            HeaderInfo(
                card.title.name,
                listOf(card.title.year?.toString(), durationLabel(choice.durationMs), "Просмотрено".takeIf { watched }),
                card.logo,
                card.backdrop,
                card.title.poster
            )
        )
        Column(Modifier.offset(52.dp, 218.dp)) {
            Technical(api, choice, Modifier, maxRows = 3)

            Spacer(Modifier.height(20.dp))
            if (progress != null && !watched && (choice.durationMs ?: 0) > 0) {
                Progress(progress.positionMs, checkNotNull(choice.durationMs), Modifier.width(310.dp))
                Spacer(Modifier.height(18.dp))
            }
            Row(horizontalArrangement = Arrangement.spacedBy(14.dp), verticalAlignment = Alignment.CenterVertically) {
                for (button in actions) {
                    val selected = action == button
                    val ink = if (selected) Night else Color.White
                    val dimensions = if (button == FilmAction.MARK) Modifier.size(44.dp) else Modifier.height(44.dp)
                    Row(
                        dimensions.background(
                            if (selected) Color.White else Color.White.copy(alpha = .16f),
                            CircleShape
                        )
                            .padding(horizontal = if (button == FilmAction.MARK) 0.dp else 22.dp),
                        horizontalArrangement = Arrangement.Center,
                        verticalAlignment = Alignment.CenterVertically
                    ) {
                        when (button) {
                            FilmAction.PLAY -> {
                                Canvas(Modifier.size(16.dp)) {
                                    drawPath(
                                        Path().apply {
                                            moveTo(2f, 0f)
                                            lineTo(size.width, center.y)
                                            lineTo(2f, size.height)
                                            close()
                                        },
                                        ink
                                    )
                                }
                                Spacer(Modifier.width(10.dp))
                                Text(label, fontWeight = FontWeight.SemiBold, color = ink, fontSize = 16.sp)
                            }
                            FilmAction.MARK -> Box(
                                Modifier.size(23.dp).then(
                                    if (watched) {
                                        Modifier.background(ink, CircleShape)
                                    } else {
                                        Modifier.border(1.7.dp, ink, CircleShape)
                                    }
                                ),
                                contentAlignment = Alignment.Center
                            ) {
                                Tick(
                                    if (!watched) {
                                        ink
                                    } else if (selected) {
                                        Color.White
                                    } else {
                                        Night
                                    }
                                )
                            }
                            FilmAction.VERSION -> Text("Версии", color = ink, fontSize = 16.sp)
                        }
                    }
                }
            }
            Spacer(Modifier.height(14.dp))
            if (action == FilmAction.MARK) {
                Text(markLabel, fontSize = 14.sp)
            } else if (movie.variants.size > 1) {
                Text(choice.label(), Modifier.width(550.dp), maxLines = 1, overflow = TextOverflow.Ellipsis)
            }
        }
    }
    if (picker) {
        Choices(variants, choice, false, { picker = false }) {
            page.variant = it.entry.variantId
            picker = false
            page.action = 0
        }
    }
}

@Composable
private fun Unavailable() {
    Box(Modifier.padding(52.dp)) { Text("Видео недоступно. Нажмите «Назад».") }
}

@Composable
private fun Choices(
    choices: List<Choice>,
    current: Choice,
    mark: Boolean,
    close: () -> Unit,
    choose: (Choice) -> Unit
) {
    Dialog(onDismissRequest = close) {
        val focus = remember { FocusRequester() }
        val index = choices.indexOf(current).coerceAtLeast(0)
        val shape = RoundedCornerShape(20.dp)
        var pressed by remember { mutableStateOf(false) }
        Column(
            Modifier.background(Color(0xE635363B), shape).border(1.dp, Color.White.copy(alpha = .24f), shape)
                .padding(18.dp).onPreviewKeyEvent {
                    // При удержании окно появляется до отпускания ОК. Выбор
                    // копии требует отдельного нажатия уже внутри окна.
                    val key = it.nativeKeyEvent
                    if (!key.isSelectKey) return@onPreviewKeyEvent false
                    when (key.action) {
                        KeyEvent.ACTION_DOWN -> {
                            if (key.repeatCount == 0) pressed = true
                            key.repeatCount > 0
                        }
                        KeyEvent.ACTION_UP -> {
                            val ignore = !pressed || key.isCanceled
                            pressed = false
                            ignore
                        }
                        else -> false
                    }
                },
            verticalArrangement = Arrangement.spacedBy(12.dp)
        ) {
            Text(if (mark) "Изменить отметку" else "Версии", Modifier.padding(start = 10.dp), fontSize = 20.sp)
            LazyColumn(
                state = androidx.compose.foundation.lazy.rememberLazyListState(index),
                verticalArrangement = Arrangement.spacedBy(6.dp)
            ) {
                itemsIndexed(choices) { i, option ->
                    val watched = option.progress?.watched == true
                    val label = when {
                        !mark -> ""
                        watched -> "Снять отметку"
                        else -> "Отметить"
                    }
                    val modifier = if (index == i) Modifier.focusRequester(focus) else Modifier
                    LibraryButton(option.label(), label, modifier) { choose(option) }
                }
                item { LibraryButton("Отмена", "", action = close) }
            }
        }
        LaunchedEffect(Unit) { focus.requestFocus() }
    }
}

@Composable
private fun Technical(api: ClientApi, choice: Choice, modifier: Modifier, maxRows: Int) {
    val id = checkNotNull(choice.entry.variantId)
    var analysis by remember(id) { mutableStateOf<Analysis?>(null) }
    LaunchedEffect(id) {
        delay(150)
        try {
            analysis = withContext(Dispatchers.IO) { api.variant(id).details.analysis }
        } catch (_: IOException) {
            // Отсутствие анализа не блокирует ОК.
        }
    }
    val badges = analysis?.badges(disc = choice.playlist != null)
        ?: listOfNotNull(choice.quality, "Blu-ray".takeIf { choice.playlist != null })
    val width = 520.dp
    val gap = 7.dp
    val padding = 8.dp
    val style = TextStyle(fontSize = 13.sp, lineHeight = 16.sp, fontWeight = FontWeight.Medium)
    val density = LocalDensity.current
    val measurer = rememberTextMeasurer()
    val rows = remember(badges, density, measurer, maxRows) {
        with(density) {
            badgeRows(badges, width.roundToPx(), gap.roundToPx(), maxRows) {
                measurer.measure(it, style, maxLines = 1).size.width + 2 * padding.roundToPx()
            }
        }
    }
    Column(modifier.width(width).heightIn(min = 36.dp), verticalArrangement = Arrangement.spacedBy(5.dp)) {
        for (row in rows) {
            Row(horizontalArrangement = Arrangement.spacedBy(gap)) {
                for (label in row) {
                    Text(
                        label,
                        Modifier.background(Color.Black.copy(alpha = .48f), RoundedCornerShape(5.dp))
                            .padding(horizontal = padding, vertical = 4.dp),
                        style = style,
                        maxLines = 1,
                        overflow = TextOverflow.Ellipsis
                    )
                }
            }
        }
    }
}
