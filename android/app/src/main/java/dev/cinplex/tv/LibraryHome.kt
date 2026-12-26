package dev.cinplex.tv

import androidx.compose.animation.core.CubicBezierEasing
import androidx.compose.animation.core.animateFloatAsState
import androidx.compose.animation.core.tween
import androidx.compose.foundation.background
import androidx.compose.foundation.border
import androidx.compose.foundation.layout.Arrangement
import androidx.compose.foundation.layout.Box
import androidx.compose.foundation.layout.Row
import androidx.compose.foundation.layout.fillMaxWidth
import androidx.compose.foundation.layout.offset
import androidx.compose.foundation.layout.padding
import androidx.compose.foundation.layout.size
import androidx.compose.foundation.shape.RoundedCornerShape
import androidx.compose.runtime.Composable
import androidx.compose.runtime.LaunchedEffect
import androidx.compose.runtime.getValue
import androidx.compose.runtime.key
import androidx.compose.runtime.mutableIntStateOf
import androidx.compose.runtime.mutableStateMapOf
import androidx.compose.runtime.mutableStateOf
import androidx.compose.runtime.remember
import androidx.compose.runtime.setValue
import androidx.compose.ui.Alignment
import androidx.compose.ui.Modifier
import androidx.compose.ui.geometry.Offset
import androidx.compose.ui.graphics.Brush
import androidx.compose.ui.graphics.Color
import androidx.compose.ui.graphics.graphicsLayer
import androidx.compose.ui.text.font.FontWeight
import androidx.compose.ui.unit.dp
import androidx.compose.ui.unit.sp
import androidx.tv.material3.Text
import java.io.IOException
import kotlin.math.abs
import kotlinx.coroutines.Dispatchers
import kotlinx.coroutines.async
import kotlinx.coroutines.awaitAll
import kotlinx.coroutines.coroutineScope
import kotlinx.coroutines.delay
import kotlinx.coroutines.withContext

internal class HomePosition(private val restoredOffsets: Map<Shelf, Int> = emptyMap()) {
    var shelf by mutableStateOf<Shelf?>(null)
    private var direction by mutableIntStateOf(1)
    val selections = mutableStateMapOf<Shelf, Destination>()
    var rows: List<HomeRow>? = null
    val previews = mutableStateMapOf<Destination, PreviewInfo>()

    fun offsets() = rows?.associate { it.shelf to it.offset } ?: restoredOffsets

    fun rowIndex(rows: List<HomeRow>) = rows.indexOfFirst { it.shelf == shelf }.coerceAtLeast(0)

    fun backFromMenu(): Boolean {
        val top = rows?.firstOrNull()?.shelf ?: return false
        if (shelf != Shelf.MENU || top == Shelf.MENU) return false
        shelf = top
        direction = 1
        return true
    }

    // Удержание кнопки может дать несколько событий между двумя кадрами.
    // При каждом шаге и ОК читаем последний выбор, даже если его ещё не нарисовали.
    fun move(rows: List<HomeRow>, dx: Int, dy: Int) {
        val order = rowIndex(rows)
        if (dy != 0) {
            shelf = rows[(order + dy).coerceIn(rows.indices)].shelf
            direction = 1
            return
        }
        val row = rows[order]
        val index = row.items.focusIndex(selections[row.shelf])
        if (dx > 0 && index == row.items.lastIndex && row.failed) {
            row.failed = false
        } else {
            val next = (index + dx).coerceIn(row.items.indices)
            if (next != index) direction = next - index
            selections[row.shelf] = row.items[next].target
        }
    }

    fun neighbors(items: List<Tile>, index: Int): List<String> {
        fun photo(i: Int) = items.getOrNull(i)?.let { previews[it.target]?.card?.backdrop }
        val current = photo(index)
        return listOfNotNull(photo(index + direction), photo(index - direction)).distinct().filterNot { it == current }
    }

    fun select(rows: List<HomeRow>): Destination {
        val row = rows[rowIndex(rows)]
        shelf = row.shelf
        val target = row.items[row.items.focusIndex(selections[row.shelf])].target
        selections[row.shelf] = target
        return target
    }
}

internal class HomeRow(val shelf: Shelf, page: CatalogPage<Tile>) {
    var items by mutableStateOf(page.items)
    var more by mutableStateOf(page.more)
    var failed by mutableStateOf(false)
    var offset = items.size
    val refreshed = mutableSetOf<Destination>()
}

@OptIn(kotlinx.coroutines.ExperimentalCoroutinesApi::class)
private val previewDispatcher = Dispatchers.IO.limitedParallelism(2)

internal data class PreviewInfo(
    val card: Card? = null,
    val season: SeasonInfo? = null,
    val choice: Choice? = null,
    val duration: Long? = choice?.durationMs,
    val episode: String? = null
)

// Загружаем подробности только для видимых карточек. Сбой обогащения
// не закрывает доступ к строке и не мешает открыть карточку по ОК.
private fun ClientApi.preview(tile: Tile) = when (val target = tile.target) {
    is Destination.Film -> {
        val movie = movie(target.id)
        PreviewInfo(movie.card, choice = movie.variants.preferred(target.variant))
    }
    is Destination.Show -> {
        val series = series(target.id)
        val info = series.visibleSeason(target)
        val next = target.season?.let { number -> season(target.id, number).let { it.episodes[it.focusIndex(null)] } }
        PreviewInfo(series.card, info, next?.variants?.preferred(), episode = next?.numbers)
    }
    is Destination.File -> PreviewInfo(duration = variant(target.variant).durationMs)
    else -> PreviewInfo()
}

// Ноль — текущая секция. Над ней шаг включает место под сведения,
// под ней видны только названия рядов и постеры.
internal object ShelfMotion {
    const val DURATION_MS = 283
    val easing = CubicBezierEasing(.33f, .06f, .62f, 1f)
    private const val HEADING = 231f
    private const val STEP = 239f
    private const val TITLE = 66f

    fun headingY(distance: Float) = HEADING + distance * (if (distance <= 0f) HEADING + STEP else STEP)

    // Только сведения между рядами немного выдвигаются из-под заголовка.
    // Начинаем проявление, когда для них уже освободилось место.
    fun titleY(distance: Float) = headingY(distance) - (HEADING - TITLE) + 72f * distance.coerceAtLeast(0f)

    fun titleAlpha(distance: Float) = (1f - distance / .45f).coerceIn(0f, 1f)
}

private fun HomeRow.header(position: HomePosition, active: Boolean): HeaderInfo {
    val index = items.focusIndex(position.selections[shelf])
    val tile = items[index]
    val info = position.previews[tile.target]
    val season = info?.season
    val year = season?.year ?: tile.year ?: info?.card?.title?.year
    val facts = when {
        season != null -> listOf(
            year?.toString(),
            seasonName(season.number),
            info.episode?.let { "Серия $it" } ?: episodes(season.episodeCount)
        )
        tile.seasons > 0 -> listOf(year?.toString(), seasons(tile.seasons))
        else -> listOf(year?.toString(), durationLabel(info?.duration))
    }
    return HeaderInfo(
        tile.name,
        facts,
        info?.card?.logo,
        info?.card?.backdrop,
        tile.coverUrl(info),
        scene = when (tile.target) {
            Destination.Videos -> MenuScene.ARCHIVE
            Destination.Settings -> MenuScene.LENS
            else -> null
        },
        menu = when (tile.target) {
            Destination.Videos -> "Все папки и файлы, в том числе без карточки"
            Destination.Settings -> "Звук, буферизация и подключение"
            else -> null
        },
        pending = shelf != Shelf.MENU && info == null,
        shelf = shelf,
        neighbors = if (active && info != null) position.neighbors(items, index) else emptyList()
    )
}

@Composable
internal fun LibraryHome(
    api: ClientApi,
    header: LibraryHeader,
    position: HomePosition,
    navigate: (Destination) -> Unit
) {
    val store = header.store
    val initial = remember { position.rows }
    val offsets = remember { position.offsets() }
    Load(
        initial = initial,
        loaded = { fresh ->
            position.rows = fresh
            // Запоминаем и неявный выбор первой плитки, пока порядок рядов не изменился.
            position.select(fresh)
            val targets = fresh.flatMapTo(mutableSetOf()) { row -> row.items.map { it.target } }
            position.previews.keys.retainAll(targets)
        },
        read = {
            coroutineScope {
                Shelf.entries.map { shelf ->
                    async {
                        var page = api.shelf(shelf, 0)
                        val items = page.items.toMutableList()
                        val previous = offsets[shelf] ?: 0
                        while (page.more && items.size < previous && page.items.isNotEmpty()) {
                            page = api.shelf(shelf, items.size)
                            items.addAll(page.items)
                        }
                        HomeRow(shelf, CatalogPage(items.distinctBy { it.target }, page.more))
                    }
                }.awaitAll().filter { it.items.isNotEmpty() }
            }
        }
    ) { rows ->
        val intro = LocalLaunch.current
        if (intro != null) {
            androidx.compose.runtime.SideEffect {
                intro.coversNeeded = rows.take(2).filter { it.shelf != Shelf.MENU }.sumOf { minOf(7, it.items.size) }
            }
        }
        val previews = position.previews
        val rowIndex = position.rowIndex(rows)
        val current = rows[rowIndex]
        val index = current.items.focusIndex(position.selections[current.shelf])
        val tile = current.items[index]
        LaunchedEffect(current, current.items.size, index >= current.items.size - 7, current.failed) {
            if (!current.more || index < current.items.size - 7 || current.failed) return@LaunchedEffect
            try {
                val next = withContext(Dispatchers.IO) { api.shelf(current.shelf, current.offset) }
                current.offset += next.items.size
                val merged = (current.items + next.items).distinctBy { it.target }
                current.more = next.more && merged.size > current.items.size
                current.items = merged
            } catch (_: IOException) {
                current.failed = true
            }
        }
        Pad(
            "${current.shelf.heading}, ${tile.name}",
            move = { dx, dy -> position.move(rows, dx, dy) },
            select = { navigate(position.select(rows)) }
        ) {
            val scroll = key(rows.map { it.shelf }) {
                animateFloatAsState(
                    rowIndex.toFloat(),
                    tween(ShelfMotion.DURATION_MS, easing = ShelfMotion.easing),
                    label = "shelves"
                )
            }
            header.PresentShelves(rows.map { it.header(position, it == current) }, rowIndex, scroll)
            // Всего три ряда с LazyRow и меню. Не создаём и не убираем целый
            // ряд на пике скорости. Позицию читают только слои при отрисовке.
            rows.forEachIndexed { order, row ->
                if (intro != null && order > 1) return@forEachIndexed
                key(row.shelf) {
                    val selected = row.items.focusIndex(position.selections[row.shelf])
                    val active = row == current
                    val expanded = order <= rowIndex
                    Box(
                        Modifier.fillMaxWidth().graphicsLayer {
                            translationY = ShelfMotion.headingY(order - scroll.value).dp.toPx()
                        }
                    ) {
                        if (row.shelf == Shelf.MENU) {
                            Row(
                                Modifier.padding(start = 52.dp, top = 156.dp),
                                horizontalArrangement = Arrangement.spacedBy(18.dp)
                            ) {
                                row.items.forEachIndexed { index, tile ->
                                    MenuTile(tile, active && index == selected)
                                }
                            }
                            return@Box
                        }
                        Row(
                            Modifier.fillMaxWidth().padding(horizontal = 52.dp),
                            horizontalArrangement = Arrangement.SpaceBetween,
                            verticalAlignment = Alignment.CenterVertically
                        ) {
                            Text(row.shelf.heading, fontSize = 20.sp, fontWeight = FontWeight.Bold)
                            if (row.failed) {
                                Text("Не удалось загрузить ещё   →   Повторить", fontSize = 14.sp)
                            } else if (expanded && row.items.size > 6) {
                                Text(
                                    "${selected + 1}  /  ${row.items.size}" + if (row.more) "+" else "",
                                    color = Color.White.copy(alpha = .7f),
                                    fontSize = 14.sp
                                )
                            }
                        }
                        Strip(row.items.size, selected, Modifier.offset(y = 26.dp)) { i ->
                            val item = row.items[i]
                            val focused = expanded && i == selected
                            val data = previews[item.target]
                            if (intro != null && i >= 7) {
                                Box(Modifier.size(122.dp, 183.dp))
                            } else {
                                val distance = if (active) abs(i - selected) else null
                                Preview(api, store, row, item, distance, i == selected, position)
                                Cover(
                                    store,
                                    item.coverUrl(data),
                                    item.name,
                                    focused,
                                    item.progress ?: data?.choice?.progress,
                                    data?.duration,
                                    waiting = item.awaitingSeason && data == null,
                                    launchCover = if (intro != null) row.shelf to i else null
                                )
                            }
                        }
                    }
                }
            }
        }
    }
}

// В «Продолжить просмотр» сервер уже выбрал афишу сезона.
internal val Tile.awaitingSeason get() = target is Destination.Show && target.season == null && seasons == 1

internal fun Tile.coverUrl(info: PreviewInfo?) = when {
    awaitingSeason && info == null -> null
    awaitingSeason -> info?.season?.poster ?: poster
    else -> poster
}

@Composable
private fun Preview(
    api: ClientApi,
    store: ArtworkStore,
    row: HomeRow,
    item: Tile,
    distance: Int?,
    selected: Boolean,
    position: HomePosition
) {
    val target = item.target
    val focused = distance == 0
    val intro = LocalLaunch.current
    if (intro != null && !focused && !item.awaitingSeason) return
    val wait = when {
        focused -> 0L
        item.awaitingSeason -> 65L
        distance == 1 -> 150L
        distance != null || selected -> 220L
        else -> return
    }
    LaunchedEffect(row, item, wait) {
        if (target in row.refreshed) return@LaunchedEffect
        delay(wait)
        try {
            position.previews[target] = withContext(previewDispatcher) { api.preview(item) }
            row.refreshed.add(target)
        } catch (_: IOException) {
            // Ошибка открывает текст и запасную афишу. Повторим при смене фокуса.
            if (target !in position.previews) position.previews[target] = PreviewInfo()
        }
    }
    val logo = position.previews[target]?.card?.logo
    LaunchedEffect(logo, focused, intro) {
        if (!focused && logo != null && intro == null) {
            delay(180)
            store.load(logo, ArtKind.LOGO)
        }
    }
}

@Composable
private fun MenuTile(tile: Tile, selected: Boolean) {
    val scale by animateFloatAsState(if (selected) 1.055f else 1f, tween(120), label = "tile")
    val shape = RoundedCornerShape(13.5.dp)
    val color = Color.White
    val gradient = Brush.linearGradient(
        listOf(color.copy(alpha = if (selected) .25f else .17f), color.copy(alpha = if (selected) .1f else .08f))
    )
    Box(
        Modifier.size(108.dp, 99.dp).graphicsLayer {
            scaleX = scale
            scaleY = scale
        }
            .background(gradient, shape)
            .then(if (selected) Modifier.border(3.dp, Color.White, shape) else Modifier),
        contentAlignment = Alignment.Center
    ) {
        Glyph(if (tile.target == Destination.Videos) Symbol.VIDEOS else Symbol.GEAR, 46)
    }
}
