package dev.cinplex.tv

import androidx.activity.compose.BackHandler
import androidx.compose.foundation.background
import androidx.compose.foundation.layout.Arrangement
import androidx.compose.foundation.layout.Box
import androidx.compose.foundation.layout.Column
import androidx.compose.foundation.layout.fillMaxSize
import androidx.compose.foundation.layout.padding
import androidx.compose.foundation.shape.RoundedCornerShape
import androidx.compose.runtime.Composable
import androidx.compose.runtime.LaunchedEffect
import androidx.compose.runtime.getValue
import androidx.compose.runtime.key
import androidx.compose.runtime.mutableIntStateOf
import androidx.compose.runtime.mutableStateMapOf
import androidx.compose.runtime.mutableStateOf
import androidx.compose.runtime.remember
import androidx.compose.runtime.saveable.rememberSaveable
import androidx.compose.runtime.setValue
import androidx.compose.ui.Alignment
import androidx.compose.ui.Modifier
import androidx.compose.ui.focus.FocusRequester
import androidx.compose.ui.focus.focusRequester
import androidx.compose.ui.graphics.Color
import androidx.compose.ui.platform.LocalContext
import androidx.compose.ui.platform.LocalWindowInfo
import androidx.compose.ui.unit.dp
import androidx.compose.ui.window.Dialog
import androidx.tv.material3.Button
import androidx.tv.material3.Text
import java.io.IOException
import kotlinx.coroutines.Dispatchers
import kotlinx.coroutines.delay
import kotlinx.coroutines.withContext

@Composable
internal fun Catalog(home: HomeTransport, exit: () -> Unit, reconnect: () -> Unit, forget: () -> Unit) {
    val context = LocalContext.current
    LaunchedEffect(home) {
        withContext(Dispatchers.IO) {
            val folder = context.noBackupFilesDir
            folder.listFiles()?.filter { it.name.matches(Regex("diagnostics-[a-f0-9]{64}\\.jsonl")) }
                ?.filter { System.currentTimeMillis() - it.lastModified() > 7L * 24 * 3600 * 1000 }
                ?.forEach { it.delete() }
            home.journal.attach(java.io.File(folder, "diagnostics-${home.progressKey}.jsonl"))
            while (true) {
                delay(1_000)
                try {
                    home.journal.flush()
                } catch (_: IOException) {
                    // ReportJournal остановил запись. Просмотр продолжается.
                }
            }
        }
    }
    val api = remember(home) { ClientApi(home) }
    val window = LocalWindowInfo.current.containerSize
    val store = remember(home, window) { ArtworkStore(home::image, window) }
    val sync = checkNotNull(rememberWatchSync(home))
    Library(
        api,
        store,
        home,
        exit = exit,
        forget = forget,
        open = { request ->
            val id = request.id
            val video = withContext(Dispatchers.IO) { api.prepare(api.variant(id).details) }
            if (request.watched != null) {
                sync.setWatched(api, id, video, request.watched)
                null
            } else {
                sync.begin(id, video.copy(heading = request.heading))
            }
        },
        sync = sync,
        files = { close ->
            Videos(api, home, sync, store) { retry -> if (retry) reconnect() else close() }
        }
    )
}

// null — обычный запуск. У ручной команды всегда есть целевое состояние.
internal data class OpenRequest(val id: Long, val watched: Boolean? = null, val heading: PlaybackHeading? = null)

internal class DetailPosition(val destination: Destination) {
    var season by mutableStateOf<Int?>(null)
    var episode by mutableStateOf<Long?>(null)
    var variant by mutableStateOf((destination as? Destination.Film)?.variant)
    var action by mutableIntStateOf(0)

    // У каждой серии своя выбранная копия, в том числе у соседних кадров.
    val episodeCopies = mutableStateMapOf<Long, Long>()
    var marking by mutableStateOf(false)
    val marks = mutableStateMapOf<Long, Boolean>()

    // Обновляем только подтверждённую копию без перезагрузки экрана и потери фокуса.
    fun updated(choice: Choice): Choice {
        val watched = marks[choice.entry.variantId] ?: return choice
        return choice.copy(progress = if (watched) WatchProgress(0, true) else null)
    }
}

@Composable
internal fun Library(
    api: ClientApi,
    store: ArtworkStore,
    transport: HomeTransport,
    exit: () -> Unit,
    open: suspend (OpenRequest) -> Video?,
    sync: WatchSync,
    files: @Composable (() -> Unit) -> Unit,
    forget: () -> Unit
) {
    val reconnect = LocalReconnect.current
    val home = rememberSaveable(saver = homeSaver) { HomePosition() }
    val header = remember(store) { LibraryHeader(store) }
    var stack by rememberSaveable(stateSaver = stackSaver) { mutableStateOf(emptyList<DetailPosition>()) }
    val page = stack.lastOrNull()
    val destination = page?.destination
    val playback = rememberPlayback(sync)
    var saving by remember { mutableStateOf<Long?>(null) }
    var launch by remember { mutableStateOf<OpenRequest?>(null) }
    var error by remember { mutableStateOf<String?>(null) }

    fun back() {
        if (stack.isNotEmpty()) {
            stack = stack.dropLast(1)
        } else if (!home.backFromMenu()) {
            exit()
        }
    }

    fun navigate(target: Destination) {
        stack = stack + DetailPosition(target)
    }

    BackHandler(enabled = !playback.open && destination != Destination.Videos) {
        when {
            launch == null -> back()
            launch?.watched == null -> launch = null
        }
    }

    LaunchedEffect(launch) {
        val request = launch ?: return@LaunchedEffect
        try {
            val video = open(request)
            if (request.watched != null) {
                page?.marks?.set(request.id, request.watched)
            } else {
                page?.marks?.clear()
                store.clear()
                playback.start(checkNotNull(video))
            }
        } catch (_: AccessDenied) {
            reconnect?.invoke()
        } catch (_: IOException) {
            error = when (request.watched) {
                true -> "Не удалось подтвердить отметку."
                false -> "Не удалось снять отметку. Проверьте подключение и версию сервера."
                null -> "Не удалось открыть оригинал."
            }
        }
        page?.marking = false
        launch = null
    }

    if (playback.open) {
        Playback(playback, transport) {
            saving = playback.video?.session?.variant
            playback.close()
        }
        return
    }
    saving?.let { id ->
        // Выход из Playback уже поставил итог в очередь. Читаем карточку
        // после подтверждения, иначе можно показать старую позицию.
        LaunchedEffect(id) {
            try {
                sync.flush(id)
            } catch (_: IOException) {
                // WatchSync сам повторит отправку.
            }
            saving = null
        }
        Loading()
        return
    }
    when (destination) {
        Destination.Videos -> {
            files(::back)
            return
        }
        Destination.Settings -> {
            Settings(store, transport, forget)
            return
        }
        else -> Unit
    }

    TvLayout {
        if (page == null && launch == null && error == null && !BuildConfig.DEBUG) {
            TvUpdates(open = false) {}
        }
        Box(Modifier.fillMaxSize()) {
            header.Draw(inDetail = page != null)
            key(page) {
                if (page == null) {
                    LibraryHome(api, header, home, ::navigate)
                } else {
                    LibraryDetail(api, header, page, ::navigate) {
                        if (launch == null) {
                            page.marking = it.watched != null
                            if (!page.marking) playback.request()
                            launch = it
                        }
                    }
                }
            }
        }
        if (launch != null && launch?.watched == null || error != null) {
            Dialog(onDismissRequest = {
                launch = null
                error = null
            }) {
                Column(
                    Modifier.background(Night, RoundedCornerShape(16.dp)).padding(28.dp),
                    verticalArrangement = Arrangement.spacedBy(14.dp)
                ) {
                    Text(error ?: "Открываем видео…")
                    if (error != null) {
                        val focus = remember { FocusRequester() }
                        Button({ error = null }, Modifier.focusRequester(focus)) { Text("Закрыть") }
                        LaunchedEffect(Unit) { focus.requestFocus() }
                    }
                }
            }
        }
    }
}

@Composable
internal fun <T : Any> Load(
    initial: T? = null,
    read: suspend () -> T,
    loaded: (T) -> Unit = {},
    content: @Composable (T) -> Unit
) {
    var data by remember { mutableStateOf(initial) }
    var attempts by remember { mutableIntStateOf(0) }
    var error by remember { mutableStateOf<String?>(null) }
    val reconnect = LocalReconnect.current
    LaunchedEffect(attempts) {
        error = null
        try {
            data = withContext(Dispatchers.IO) { read() }.also(loaded)
        } catch (_: AccessDenied) {
            data = null
            error = "Доступ отозван."
            reconnect?.invoke()
        } catch (e: IOException) {
            data = null
            if (reconnect != null && e.connectionLost()) {
                reconnect()
            } else {
                error = "Не удалось открыть каталог. Проверьте подключение к серверу."
            }
        }
    }
    val value = data
    when {
        value != null -> content(value)
        error == null -> Unit
        else -> Pad("Повторить", { _, _ -> }, { attempts++ }) {
            val intro = LocalLaunch.current
            androidx.compose.runtime.SideEffect { intro?.destinationReady = true }
            Column(
                Modifier.align(Alignment.Center).background(Night).padding(18.dp),
                verticalArrangement = Arrangement.spacedBy(18.dp)
            ) {
                Text(error.orEmpty())
                Text("ОК — повторить", color = Lilac)
            }
        }
    }
}
