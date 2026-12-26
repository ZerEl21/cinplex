package dev.cinplex.tv

import androidx.activity.compose.BackHandler
import androidx.compose.foundation.layout.Arrangement
import androidx.compose.foundation.layout.Column
import androidx.compose.foundation.layout.Row
import androidx.compose.foundation.layout.Spacer
import androidx.compose.foundation.layout.height
import androidx.compose.foundation.layout.heightIn
import androidx.compose.foundation.layout.padding
import androidx.compose.foundation.layout.width
import androidx.compose.foundation.rememberScrollState
import androidx.compose.foundation.verticalScroll
import androidx.compose.runtime.Composable
import androidx.compose.runtime.LaunchedEffect
import androidx.compose.runtime.getValue
import androidx.compose.runtime.key
import androidx.compose.runtime.mutableIntStateOf
import androidx.compose.runtime.mutableStateOf
import androidx.compose.runtime.remember
import androidx.compose.runtime.rememberCoroutineScope
import androidx.compose.runtime.saveable.rememberSaveable
import androidx.compose.runtime.setValue
import androidx.compose.ui.Alignment
import androidx.compose.ui.Modifier
import androidx.compose.ui.focus.FocusRequester
import androidx.compose.ui.focus.focusRequester
import androidx.compose.ui.graphics.Color
import androidx.compose.ui.platform.LocalContext
import androidx.compose.ui.text.font.FontWeight
import androidx.compose.ui.unit.dp
import androidx.compose.ui.unit.sp
import androidx.tv.material3.Text
import java.io.IOException
import kotlinx.coroutines.Dispatchers
import kotlinx.coroutines.delay
import kotlinx.coroutines.launch
import kotlinx.coroutines.withContext

internal enum class SettingsPage(val title: String, val parent: SettingsPage? = null, val row: Int = 0) {
    ROOT("Настройки"),
    AUDIO("Вывод звука", ROOT),
    CHANNELS("Декодирование", AUDIO),
    BUFFER("Буферизация", ROOT, 1),
    DV7("Совместимость Dolby Vision 7", ROOT, 2),
    DECODER("Приоритетный декодер DV7", DV7, 2),
    NETWORK("Домашняя сеть", ROOT, 3),
    REPORT("Диагностика", ROOT, 4),
    PROBES("Проверка скорости", REPORT, 3),
    SIZE("Запас видео", BUFFER),
    BLOCK("Размер блока чтения", BUFFER, 1),
    FORGET("Забыть сервер?", NETWORK, 1)
}

private val AudioMode.hint get() = when (this) {
    AudioMode.DECODE -> "Громкость можно менять пультом телевизора или приставки. Нажмите ОК для выбора каналов."
    AudioMode.PASSTHROUGH ->
        "Громкость может регулироваться только на ресивере. " +
            "Если формат не поддерживается, плеер попробует PCM."
}

@Composable
internal fun Settings(store: ArtworkStore, home: HomeTransport, forget: () -> Unit) {
    val context = LocalContext.current
    var audio by remember { mutableStateOf(AudioSettings.read(context)) }
    var buffer by remember { mutableStateOf(NetworkBuffer.read(context)) }
    var dv7 by remember { mutableStateOf(Dv7Settings.read(context)) }
    var decoders by remember { mutableStateOf<List<String>?>(null) }
    var page by rememberSaveable { mutableStateOf(SettingsPage.ROOT) }
    var focus by rememberSaveable { mutableIntStateOf(0) }
    val scope = rememberCoroutineScope()
    val journal = home.journal
    var recording by remember { mutableStateOf(journal.recording) }
    var saved by remember { mutableStateOf(journal.saved) }
    var busy by remember { mutableStateOf(false) }
    var message by remember { mutableStateOf("") }
    var updates by remember { mutableStateOf(false) }
    var about by rememberSaveable { mutableStateOf(false) }
    LaunchedEffect(page) {
        if (page == SettingsPage.DV7 || page == SettingsPage.DECODER) {
            val names = decoders ?: withContext(Dispatchers.IO) { dv7DecoderNames() }
            if (names.size < 2 && (page == SettingsPage.DECODER || focus == 2)) {
                page = SettingsPage.DV7
                focus = 0
            }
            decoders = names
        }
    }

    fun applyDv7(settings: Dv7Settings) {
        settings.save(context)
        dv7 = settings
    }

    fun refresh() {
        if (recording && !journal.recording && !busy) message = "Запись завершена."
        recording = journal.recording
        saved = journal.saved
        if (journal.failed) message = "Ошибка записи. Проверьте свободное место на ТВ."
    }
    LaunchedEffect(home) {
        while (true) {
            refresh()
            delay(1000)
        }
    }

    fun perform(label: String = "Выполняем…", action: () -> String) {
        if (busy) return
        busy = true
        message = label
        scope.launch {
            try {
                message = withContext(Dispatchers.IO) { action() }
            } catch (_: AccessDenied) {
                message = "Доступ отозван. Подключите ТВ заново."
            } catch (_: IOException) {
                message = "Не удалось выполнить действие. Проверьте подключение и версию сервера."
            } finally {
                refresh()
                busy = false
            }
        }
    }
    val heap = NetworkBuffer.heapMiB
    val limit = NetworkBuffer.limitMiB(heap)
    val sizes = listOf(minOf(128, limit), 256).filter { it <= limit }

    fun enter(next: SettingsPage) {
        if (busy) return
        message = ""
        focus = when (next) {
            SettingsPage.AUDIO -> audio.mode.ordinal
            SettingsPage.CHANNELS -> audio.channels.ordinal
            SettingsPage.SIZE -> sizes.indexOf(buffer.targetMiB).coerceAtLeast(0)
            SettingsPage.BLOCK -> buffer.block.ordinal
            SettingsPage.DECODER -> decoders.orEmpty().indexOf(dv7.preferred) + 1
            else -> 0
        }
        page = next
    }

    fun back() {
        if (busy) return
        message = ""
        focus = page.row
        page = checkNotNull(page.parent)
    }

    fun applyAudio(selection: AudioSettings) {
        selection.save(context)
        audio = selection
        focus = SettingsPage.AUDIO.row
        page = SettingsPage.ROOT
    }

    BackHandler(enabled = page.parent != null) { back() }
    TvLayout {
        MenuBackground(store, MenuScene.LENS, Color(0x240C0717))
        TopLine()
        if (!BuildConfig.DEBUG) TvUpdates(updates, automatic = false) { updates = false }
        if (about) About { about = false }
        if (decoders == null && (page == SettingsPage.DECODER || page == SettingsPage.DV7 && focus == 2)) {
            return@TvLayout
        }
        key(page) {
            val request = remember { FocusRequester() }
            val first = remember {
                if (page == SettingsPage.DECODER) focus.coerceIn(0, decoders.orEmpty().size) else focus
            }
            val parent = page.parent
            val top = if (parent == null && !BuildConfig.DEBUG) 64.dp else 72.dp
            Column(
                Modifier.padding(start = 52.dp, top = top).width(434.dp),
                verticalArrangement = Arrangement.spacedBy(4.dp)
            ) {
                if (parent != null) {
                    Row(
                        verticalAlignment = Alignment.CenterVertically,
                        horizontalArrangement = Arrangement.spacedBy(6.dp)
                    ) {
                        Text(parent.title, color = Color.White.copy(alpha = .73f), fontSize = 15.sp)
                        Glyph(Symbol.RIGHT, 14)
                    }
                }
                val titleSize = when (page) {
                    SettingsPage.ROOT -> 42.sp
                    SettingsPage.DV7, SettingsPage.DECODER -> 27.sp
                    else -> 38.sp
                }
                Text(page.title, fontWeight = FontWeight.Bold, fontSize = titleSize)
                Spacer(Modifier.height(if (parent == null) 9.dp else 15.dp))

                @Composable
                fun option(
                    index: Int,
                    label: String,
                    icon: Symbol? = null,
                    value: String = "",
                    detail: String = "",
                    checked: Boolean = false,
                    next: SettingsPage? = null,
                    action: () -> Unit = { enter(checkNotNull(next)) }
                ) {
                    val row = if (parent == null && !BuildConfig.DEBUG) Modifier.height(43.dp) else Modifier
                    MenuButton(
                        label,
                        if (first == index) row.focusRequester(request) else row,
                        icon, value, detail, checked, next != null,
                        onFocus = { focus = index }, action = action
                    )
                }

                val hint = when (page) {
                    SettingsPage.ROOT -> {
                        option(0, "Вывод звука", Symbol.SOUND, audio.title, next = SettingsPage.AUDIO)
                        option(1, "Буферизация", Symbol.BUFFER, next = SettingsPage.BUFFER)
                        option(2, "Совместимость Dolby Vision 7", Symbol.FILM, next = SettingsPage.DV7)
                        option(3, "Домашняя сеть", Symbol.WIFI, "В сети", next = SettingsPage.NETWORK)
                        option(
                            4,
                            "Диагностика",
                            Symbol.RETRY,
                            if (recording) "Запись" else "",
                            next = SettingsPage.REPORT
                        )
                        if (!BuildConfig.DEBUG) {
                            option(5, "Обновления", Symbol.RETRY, BuildConfig.VERSION_NAME) { updates = true }
                        }
                        option(6, "О программе", Symbol.INFO) { about = true }
                        when (focus) {
                            0 -> audio.mode.hint
                            1 -> "Сколько видео загружать заранее и какими блоками читать файл."
                            2 -> "Преобразование FEL и MEL в Dolby Vision 8.1 и декодер оригинального профиля 7."
                            3 -> "Этот телевизор подключён к домашней медиатеке."
                            5 -> "Автообновление Cinplex и проверка новой версии."
                            6 -> "Версия приложения, источники данных и лицензии."
                            else -> "Отправьте отчёт на компьютер или проверьте скорость чтения видео."
                        }
                    }
                    SettingsPage.DV7 -> {
                        option(0, "Преобразование FEL в 8.1", value = if (dv7.fel) "Вкл." else "Выкл.") {
                            applyDv7(dv7.copy(fel = !dv7.fel))
                        }
                        option(1, "Преобразование MEL в 8.1", value = if (dv7.mel) "Вкл." else "Выкл.") {
                            applyDv7(dv7.copy(mel = !dv7.mel))
                        }
                        val names = decoders.orEmpty()
                        if (names.size > 1) {
                            val preferred = dv7.preferred?.takeIf { it in names }
                            option(
                                2,
                                "Приоритетный декодер DV7",
                                detail = preferred.orEmpty(),
                                value = if (preferred == null) "Авто" else "",
                                next = SettingsPage.DECODER
                            )
                        }
                        when (focus) {
                            0 ->
                                "Преобразование в 8.1 убирает дополнительный видеослой FEL. " +
                                    "Выключите для просмотра оригинала."
                            1 ->
                                "Включите, если у фильмов с MEL неверные цвета, вместо Dolby Vision " +
                                    "появляется HDR10 или видео не запускается."
                            else -> "Приоритет действует только для профиля 7 без преобразования в 8.1."
                        } + " Изменения применятся при следующем открытии видео."
                    }
                    SettingsPage.DECODER -> {
                        val names = decoders.orEmpty()
                        val selected = names.indexOf(dv7.preferred) + 1
                        Column(
                            Modifier.heightIn(max = 258.dp).verticalScroll(rememberScrollState()),
                            verticalArrangement = Arrangement.spacedBy(4.dp)
                        ) {
                            option(0, "Авто", checked = selected == 0) {
                                applyDv7(dv7.copy(preferred = null))
                                back()
                            }
                            names.forEachIndexed { index, name ->
                                option(index + 1, name, checked = selected == index + 1) {
                                    applyDv7(dv7.copy(preferred = name))
                                    back()
                                }
                            }
                        }
                        "Сначала пробуем выбранный декодер. Если он не запустится, " +
                            "автоматически попробуем другие. Приоритет действует для FEL и MEL без преобразования."
                    }
                    SettingsPage.REPORT -> {
                        option(
                            0,
                            if (recording) "Остановить запись" else "Начать запись",
                            value = if (recording) "Идёт запись" else ""
                        ) {
                            when {
                                recording -> perform {
                                    journal.flush(true)
                                    home.command("stop")
                                    "Запись завершена. Отправьте отчёт на компьютер."
                                }
                                saved -> message = "Для новой записи удалите предыдущую."
                                else -> perform {
                                    home.command("start")
                                    try {
                                        journal.start()
                                        journal.device(context)
                                    } catch (e: IOException) {
                                        home.command("discard")
                                        throw e
                                    }
                                    "Идёт запись до 30 минут. Откройте видео и повторите проблему."
                                }
                            }
                        }
                        option(1, if (saved) "Отправить запись на компьютер" else "Отправить последние 5 минут") {
                            perform("Отправляем на компьютер…") {
                                if (journal.recording) {
                                    journal.flush(true)
                                    home.command("stop")
                                }
                                if (!journal.saved) journal.device(context)
                                home.sendReport(journal.saved)
                                "ZIP сохранён на ПК. Откройте «Настройки → Диагностика» в панели сервера."
                            }
                        }
                        option(2, "Удалить запись") {
                            if (!saved) {
                                message = "Сохранённой записи нет."
                            } else if (recording) {
                                message = "Сначала остановите запись."
                            } else {
                                perform {
                                    journal.discard()
                                    home.command("discard")
                                    "Запись удалена. Готовые ZIP остаются на компьютере."
                                }
                            }
                        }
                        option(3, "Проверка скорости", next = SettingsPage.PROBES)
                        if (saved && !recording) {
                            option(4, "Отправить последние 5 минут") {
                                perform("Отправляем на компьютер…") {
                                    journal.device(context)
                                    home.sendReport(false)
                                    "ZIP за последние 5 минут сохранён на ПК. Запись осталась на ТВ."
                                }
                            }
                        }
                        message.ifEmpty {
                            when {
                                recording -> "Идёт запись. При отправке она остановится."
                                saved -> "Запись готова. Отправьте её на свой компьютер по домашней сети."
                                else -> "Отправьте последние 5 минут или включите запись до 30 минут."
                            }
                        }
                    }
                    SettingsPage.PROBES -> {
                        Probe.entries.forEach { probe ->
                            option(probe.ordinal, probe.title) {
                                if (probe != Probe.NETWORK && journal.lastVariant == null) {
                                    message = "Сначала откройте обычный видеофайл, затем вернитесь к проверке."
                                } else {
                                    perform("Проверяем скорость…") {
                                        "${probe.title} · ${home.probe(probe)} Мбит/с. Результат добавлен в журнал."
                                    }
                                }
                            }
                        }
                        message.ifEmpty {
                            "Используем до 64 МиБ с начала последнего видео. Результаты войдут в текущую запись или отчёт за 5 минут."
                        }
                    }
                    SettingsPage.AUDIO -> {
                        option(
                            AudioMode.DECODE.ordinal,
                            AudioMode.DECODE.title,
                            detail = "Воспроизводить в PCM",
                            value = audio.channels.title,
                            checked = audio.mode == AudioMode.DECODE,
                            next = SettingsPage.CHANNELS
                        )
                        option(
                            AudioMode.PASSTHROUGH.ordinal,
                            AudioMode.PASSTHROUGH.title,
                            detail = "Передать звук на ресивер",
                            checked = audio.mode == AudioMode.PASSTHROUGH
                        ) {
                            applyAudio(audio.copy(mode = AudioMode.PASSTHROUGH))
                        }
                        AudioMode.entries[focus].hint
                    }
                    SettingsPage.CHANNELS -> {
                        for (channels in DecodeChannels.entries) {
                            option(channels.ordinal, channels.title, checked = channels == audio.channels) {
                                applyAudio(AudioSettings(AudioMode.DECODE, channels))
                            }
                        }
                        when (DecodeChannels.entries[focus]) {
                            DecodeChannels.AUTO -> "Устройство выбирает число каналов. Возможен звук 5.1 или 7.1."
                            DecodeChannels.STEREO -> "Сводить многоканальный звук в два канала для стереоколонок."
                        }
                    }
                    SettingsPage.BUFFER -> {
                        option(0, "Запас видео", value = "${buffer.targetMiB} МиБ", next = SettingsPage.SIZE)
                        option(1, "Размер блока чтения", value = buffer.block.title, next = SettingsPage.BLOCK)
                        "Изменения применятся при следующем запуске видео."
                    }
                    SettingsPage.SIZE -> {
                        sizes.forEachIndexed { index, size ->
                            option(index, "$size МиБ", checked = size == buffer.targetMiB) {
                                buffer = buffer.copy(targetMiB = size)
                                buffer.save(context)
                                back()
                            }
                        }
                        "Лимит памяти приложения — $heap МиБ. Для буфера доступно до $limit МиБ."
                    }
                    SettingsPage.BLOCK -> {
                        for (block in ReadBlock.entries) {
                            option(block.ordinal, block.title, checked = block == buffer.block) {
                                buffer = buffer.copy(block = block)
                                buffer.save(context)
                                back()
                            }
                        }
                        "Размер порции данных, которую плеер читает за один раз."
                    }
                    SettingsPage.NETWORK -> {
                        option(0, "Вернуться к настройкам") { back() }
                        option(
                            1,
                            "Забыть сервер",
                            detail = "Удалить подключение на этом ТВ",
                            next = SettingsPage.FORGET
                        )
                        "Сервер подключён. Медиатека доступна."
                    }
                    SettingsPage.FORGET -> {
                        option(0, "Отмена") { back() }
                        option(1, "Забыть сервер", action = forget)
                        "Подключение удалится только на этом ТВ. Отозвать доступ можно на компьютере."
                    }
                }
                Text(
                    hint,
                    Modifier.padding(horizontal = 16.dp, vertical = 16.dp),
                    fontSize = 15.sp,
                    lineHeight = 21.sp,
                    color = Color.White.copy(alpha = .8f)
                )
            }
            LaunchedEffect(Unit) { request.requestFocus() }
        }
    }
}
