package dev.cinplex.tv

import android.os.Bundle
import androidx.activity.ComponentActivity
import androidx.activity.compose.BackHandler
import androidx.activity.compose.setContent
import androidx.activity.enableEdgeToEdge
import androidx.compose.runtime.Composable
import androidx.compose.runtime.CompositionLocalProvider
import androidx.compose.runtime.LaunchedEffect
import androidx.compose.runtime.getValue
import androidx.compose.runtime.mutableIntStateOf
import androidx.compose.runtime.mutableStateOf
import androidx.compose.runtime.remember
import androidx.compose.runtime.saveable.rememberSaveable
import androidx.compose.runtime.setValue
import androidx.compose.ui.graphics.Color
import androidx.compose.ui.platform.LocalContext
import androidx.compose.ui.tooling.preview.Preview
import androidx.tv.material3.LocalContentColor
import androidx.tv.material3.MaterialTheme
import androidx.tv.material3.darkColorScheme
import java.io.File
import java.io.IOException
import kotlinx.coroutines.Dispatchers
import kotlinx.coroutines.delay
import kotlinx.coroutines.withContext

class MainActivity : ComponentActivity() {
    override fun onCreate(savedInstanceState: Bundle?) {
        super.onCreate(savedInstanceState)
        if (!BuildConfig.DEBUG) AudioSettings.initializeChannels(this, firstRun = noteFirstRun())
        enableEdgeToEdge()
        val cold = savedInstanceState == null
        setContent { CinplexTheme { Launch(cold) { Connection(::finishAndRemoveTask) } } }
    }
}

@Composable
private fun CinplexTheme(content: @Composable () -> Unit) {
    MaterialTheme(colorScheme = darkColorScheme()) {
        CompositionLocalProvider(LocalContentColor provides Color.White, content = content)
    }
}

private const val SAMPLE = "sample.mkv"

internal object SampleLibrary : VideoLibrary {
    private val source = Entry(1, 1, "Образцы", Kind.FOLDER)
    private val sample = Entry(1, 2, "Тест пульта.mkv", Kind.VIDEO, 1)

    override fun list(folder: Entry?) = if (folder == null) listOf(source) else listOf(sample)

    override fun details(file: Entry) = Details(
        file,
        null,
        Analysis(
            false,
            1_350_000,
            "H.264",
            320,
            180,
            listOf(
                TrackInfo(1, "AAC", null, "440 Гц", 1, true, false),
                TrackInfo(2, "AAC", null, "660 Гц", 1, false, false)
            ),
            listOf(TrackInfo(3, "SRT", "rus", null, null, true, false))
        )
    )

    override fun prepare(details: Details) = Video(details.entry.name, "asset:///$SAMPLE", analysis = details.analysis)
}

@Composable
internal fun rememberWatchSync(home: HomeTransport?): WatchSync? {
    val context = LocalContext.current
    val sync = remember(home) {
        home?.let { WatchSync(File(context.noBackupFilesDir, "progress-${it.progressKey}"), it) }
    }
    LaunchedEffect(sync) {
        if (sync == null) return@LaunchedEffect
        while (true) {
            try {
                sync.retry()
            } catch (_: AccessDenied) {
                return@LaunchedEffect
            } catch (_: IOException) {
                // Нет связи. Не мешаем навигации и уже запущенному просмотру.
            }
            delay(10_000)
        }
    }
    return sync
}

@Composable
internal fun Videos(
    library: VideoLibrary,
    home: HomeTransport?,
    sync: WatchSync?,
    store: ArtworkStore? = null,
    disconnect: (Boolean) -> Unit
) {
    val path = rememberSaveable(saver = folderSaver) { FolderPath() }
    val level = path.levels.last()
    var reload by remember { mutableIntStateOf(0) }
    var entries by remember(level, reload) { mutableStateOf<List<Entry>?>(null) }
    var selected by remember(level, reload) { mutableStateOf<Entry?>(null) }
    var details by remember(selected) { mutableStateOf<Details?>(null) }
    var launch by remember { mutableStateOf<Entry?>(null) }
    val playback = rememberPlayback(sync)
    var message by remember(level, reload, selected) { mutableStateOf("") }

    BackHandler(enabled = !playback.open) {
        when {
            launch != null -> launch = null
            level.folder != null -> path.levels = path.levels.dropLast(1)
            else -> disconnect(false)
        }
    }

    path.pending?.let { ids ->
        LaunchedEffect(ids) {
            try {
                path.resolved(withContext(Dispatchers.IO) { path.resolve(library, ids) })
            } catch (_: IOException) {
                path.resolved(listOf(Level(null)))
            }
        }
    }
    if (playback.open) {
        Playback(playback, home) {
            details = null
            playback.close()
        }
        return
    }
    if (path.pending != null) {
        Loading()
        return
    }

    LaunchedEffect(level, reload) {
        try {
            entries = withContext(Dispatchers.IO) { library.list(level.folder) }
        } catch (_: AccessDenied) {
            disconnect(true)
        } catch (e: IOException) {
            entries = emptyList()
            if (home != null && e.connectionLost()) {
                disconnect(true)
            } else {
                message = "Не удалось открыть папку. ОК — найти сервер заново"
            }
        }
    }
    LaunchedEffect(selected, launch) {
        val file = selected ?: return@LaunchedEffect
        if (!file.playable || details != null || launch != null) {
            return@LaunchedEffect
        }
        // При удержании стрелки не запрашиваем сведения для каждой пройденной строки.
        // ОК обрабатывается отдельно и не ждёт эту паузу.
        if (home != null) delay(200)
        try {
            file.variantId?.let { sync?.flush(it) }
            details = withContext(Dispatchers.IO) { library.details(file) }
        } catch (_: IOException) {
            message = "Файл недоступен. ОК — обновить список"
        }
    }
    LaunchedEffect(launch) {
        val request = launch ?: return@LaunchedEffect
        try {
            val known =
                details?.takeIf { it.entry == request } ?: withContext(Dispatchers.IO) { library.details(request) }
            val video = withContext(Dispatchers.IO) { library.prepare(known) }
            val ready = if (sync != null && known.supportsProgress) {
                sync.begin(requireNotNull(request.variantId), video)
            } else {
                video
            }
            store?.clear()
            playback.start(ready)
            message = ""
        } catch (_: AccessDenied) {
            disconnect(true)
        } catch (_: IOException) {
            message = "Не удалось открыть оригинал. ОК — повторить"
        }
        launch = null
    }

    val status = when {
        launch != null -> "Открываем файл…"
        message.isNotEmpty() -> message
        entries == null -> "Загрузка…"
        entries?.isEmpty() == true -> "Список пуст"
        selected?.kind == Kind.CLIP && selected?.variantId == null -> "Клип недоступен"
        library == SampleLibrary && level.folder == null -> "Тестовые данные на устройстве. Сервер не подключён."
        else -> ""
    }
    Browser(
        store = store,
        folder = level.folder?.name,
        rows = entries,
        focus = level.focus,
        details = details,
        status = status,
        select = {
            level.focus = it.id
            selected = it
        },
        open = { item ->
            if (launch == null) {
                when (item?.kind) {
                    null -> if (home != null && message.isNotEmpty()) disconnect(true) else reload++
                    Kind.FOLDER, Kind.BLURAY -> path.levels = path.levels + Level(item)
                    Kind.VIDEO, Kind.CLIP, Kind.FEATURE -> if (item.playable) {
                        if (details == null && message.isNotEmpty()) {
                            reload++
                        } else {
                            playback.request()
                            launch = item
                        }
                    }
                }
            }
        }
    )
}

@Preview(widthDp = 960, heightDp = 540)
@Composable
private fun BrowserPreview() {
    val rows = SampleLibrary.list(SampleLibrary.list(null).first())
    CinplexTheme {
        Browser(null, "Образцы", rows, null, null, "", {}, {})
    }
}
