package dev.cinplex.tv

import androidx.compose.foundation.layout.Box
import androidx.compose.foundation.layout.offset
import androidx.compose.foundation.layout.size
import androidx.compose.runtime.Composable
import androidx.compose.runtime.SideEffect
import androidx.compose.runtime.State
import androidx.compose.runtime.getValue
import androidx.compose.runtime.key
import androidx.compose.runtime.mutableStateOf
import androidx.compose.runtime.setValue
import androidx.compose.ui.Modifier
import androidx.compose.ui.graphics.Color
import androidx.compose.ui.graphics.graphicsLayer
import androidx.compose.ui.text.font.FontWeight
import androidx.compose.ui.unit.dp
import androidx.compose.ui.unit.sp
import androidx.tv.material3.Text

internal data class BackgroundKey(val photo: String?, val poster: String?, val scene: MenuScene? = null)

internal data class HeaderInfo(
    val title: String,
    val facts: List<String?>,
    val logo: String? = null,
    val photo: String? = null,
    val poster: String? = null,
    val episode: String? = null,
    val menu: String? = null,
    val scene: MenuScene? = null,
    val pending: Boolean = false,
    val shelf: Shelf? = null,
    val neighbors: List<String> = emptyList()
) {
    // Афиша участвует в выборе цвета только при отсутствии фотографии.
    val background get() = if (pending) null else BackgroundKey(photo, poster.takeIf { photo == null }, scene)
}

// У шапки и постеров один источник положения. При входе в карточку сохраняем
// ключ ряда, чтобы до ответа сервера оставались прежние фон и логотип фильма.
private data class HeaderFrame(val items: List<HeaderInfo>, val selected: Int, val scroll: State<Float>? = null) {
    val active get() = items[selected]
}

internal class LibraryHeader(val store: ArtworkStore) {
    private var frame by mutableStateOf<HeaderFrame?>(null)

    @Composable
    fun Present(info: HeaderInfo) {
        SideEffect {
            frame = HeaderFrame(listOf(info.copy(shelf = frame?.active?.shelf)), 0)
        }
    }

    @Composable
    fun PresentShelves(items: List<HeaderInfo>, selected: Int, scroll: State<Float>) {
        SideEffect { frame = HeaderFrame(items, selected, scroll) }
    }

    @Composable
    fun Draw(inDetail: Boolean) {
        val intro = LocalLaunch.current
        val content = frame
        if (content == null) {
            if (intro == null || intro.expired) Loading()
            return
        }
        Backdrop(store, content.active)
        TopLine()
        content.items.forEachIndexed { order, info ->
            if (!inDetail || order == content.selected) {
                key(info.shelf) {
                    Box(
                        Modifier.offset(x = 52.dp).size(540.dp, 184.dp).graphicsLayer {
                            val distance = if (inDetail || content.scroll == null) 0f else order - content.scroll.value
                            translationY = ShelfMotion.titleY(distance).dp.toPx()
                            alpha = ShelfMotion.titleAlpha(distance) * (intro?.progress(2297f, 168f) ?: 1f)
                        }
                    ) {
                        Title(info, order == content.selected)
                    }
                }
            }
        }
    }

    @Composable
    private fun Title(item: HeaderInfo, active: Boolean) {
        val start = LocalLaunch.current
        val intro = androidx.compose.runtime.remember(item.title, active) { start.takeIf { active } }
        if (item.menu != null) {
            SideEffect { intro?.titleReady = true }
            Text(
                item.title,
                Modifier.offset(y = 28.dp),
                fontWeight = FontWeight.Bold,
                fontSize = 42.sp
            )
            Text(
                item.menu,
                Modifier.offset(y = 91.dp),
                fontSize = 16.sp,
                color = Color.White.copy(alpha = .8f)
            )
        } else if (!item.pending || intro?.expired == true) {
            val logo = store.picture(item.logo, ArtKind.LOGO)
            if (!logo.loading || intro?.expired == true) {
                TitleBlock(item.title, logo.art, item.facts, item.episode)
                SideEffect { intro?.titleReady = true }
            }
        }
    }
}
