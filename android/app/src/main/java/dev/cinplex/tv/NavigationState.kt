package dev.cinplex.tv

import androidx.compose.runtime.getValue
import androidx.compose.runtime.mutableStateOf
import androidx.compose.runtime.saveable.Saver
import androidx.compose.runtime.saveable.listSaver
import androidx.compose.runtime.setValue
import java.io.Serializable

// В сохранённом состоянии задачи нет выдачи каталога, фотографий или команд с пульта.
// Смещения нужны, чтобы при восстановлении найти выбор и за первой страницей ряда.
internal data class HomeSelection(
    val shelf: Shelf?,
    val selections: Map<Shelf, Destination>,
    val offsets: Map<Shelf, Int>
) : Serializable

internal val homeSaver = Saver<HomePosition, HomeSelection>(
    save = { HomeSelection(it.shelf, HashMap(it.selections), it.offsets()) },
    restore = { saved ->
        HomePosition(saved.offsets).apply {
            shelf = saved.shelf
            selections.putAll(saved.selections)
        }
    }
)

internal class Level(val folder: Entry?, var focus: Long? = null)

// Сохраняем ID выделенных строк от корня до файла. Если папка исчезла,
// остаёмся на последнем доступном уровне. Имена и пути берём заново.
internal class FolderPath(focus: LongArray? = null) {
    var pending by mutableStateOf(focus)
        private set
    var levels by mutableStateOf(listOf(Level(null)))

    fun snapshot() = pending ?: LongArray(levels.size) { levels[it].focus ?: 0L }

    fun resolve(library: VideoLibrary, ids: LongArray): List<Level> {
        val result = mutableListOf(Level(null, ids.first().takeIf { it > 0 }))
        for (next in ids.drop(1)) {
            val parent = result.last()
            val folder = library.list(parent.folder).find {
                it.id == parent.focus && (it.kind == Kind.FOLDER || it.kind == Kind.BLURAY)
            } ?: break
            result += Level(folder, next.takeIf { it > 0 })
        }
        return result
    }

    fun resolved(path: List<Level>) {
        levels = path
        pending = null
    }
}

internal val folderSaver = Saver<FolderPath, LongArray>(save = { it.snapshot() }, restore = { FolderPath(it) })

private data class DetailSelection(
    val destination: Destination,
    val season: Int?,
    val episode: Long?,
    val variant: Long?,
    val copy: Long?,
    val action: Int
) : Serializable

internal val stackSaver = listSaver<List<DetailPosition>, DetailSelection>(
    save = { stack ->
        stack.map { page ->
            DetailSelection(
                page.destination,
                page.season,
                page.episode,
                page.variant,
                page.episode?.let { page.episodeCopies[it] },
                page.action
            )
        }
    },
    restore = { stack ->
        stack.map { saved ->
            DetailPosition(saved.destination).apply {
                season = saved.season
                episode = saved.episode
                variant = saved.variant
                action = saved.action
                if (saved.episode != null && saved.copy != null) episodeCopies[saved.episode] = saved.copy
            }
        }
    }
)
