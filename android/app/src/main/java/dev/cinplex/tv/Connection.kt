package dev.cinplex.tv

import android.view.KeyEvent
import androidx.activity.compose.BackHandler
import androidx.compose.foundation.border
import androidx.compose.foundation.layout.Arrangement
import androidx.compose.foundation.layout.Box
import androidx.compose.foundation.layout.Column
import androidx.compose.foundation.layout.Row
import androidx.compose.foundation.layout.Spacer
import androidx.compose.foundation.layout.fillMaxSize
import androidx.compose.foundation.layout.height
import androidx.compose.foundation.layout.heightIn
import androidx.compose.foundation.layout.padding
import androidx.compose.foundation.layout.width
import androidx.compose.foundation.lazy.LazyColumn
import androidx.compose.foundation.lazy.itemsIndexed
import androidx.compose.foundation.text.BasicTextField
import androidx.compose.foundation.text.KeyboardActions
import androidx.compose.foundation.text.KeyboardOptions
import androidx.compose.runtime.Composable
import androidx.compose.runtime.CompositionLocalProvider
import androidx.compose.runtime.LaunchedEffect
import androidx.compose.runtime.SideEffect
import androidx.compose.runtime.derivedStateOf
import androidx.compose.runtime.getValue
import androidx.compose.runtime.key
import androidx.compose.runtime.mutableStateOf
import androidx.compose.runtime.remember
import androidx.compose.runtime.setValue
import androidx.compose.runtime.staticCompositionLocalOf
import androidx.compose.ui.Alignment
import androidx.compose.ui.Modifier
import androidx.compose.ui.focus.FocusRequester
import androidx.compose.ui.focus.focusRequester
import androidx.compose.ui.focus.onFocusChanged
import androidx.compose.ui.graphics.Color
import androidx.compose.ui.graphics.SolidColor
import androidx.compose.ui.graphics.graphicsLayer
import androidx.compose.ui.input.key.onPreviewKeyEvent
import androidx.compose.ui.platform.LocalContext
import androidx.compose.ui.text.SpanStyle
import androidx.compose.ui.text.buildAnnotatedString
import androidx.compose.ui.text.font.FontWeight
import androidx.compose.ui.text.input.ImeAction
import androidx.compose.ui.text.input.KeyboardType
import androidx.compose.ui.text.withStyle
import androidx.compose.ui.unit.dp
import androidx.compose.ui.unit.sp
import androidx.lifecycle.compose.LifecycleStartEffect
import androidx.tv.material3.MaterialTheme
import androidx.tv.material3.Text
import java.io.EOFException
import java.io.IOException
import java.net.SocketException
import java.net.SocketTimeoutException
import javax.net.ssl.SSLException
import kotlinx.coroutines.CancellationException
import kotlinx.coroutines.Dispatchers
import kotlinx.coroutines.channels.Channel
import kotlinx.coroutines.withContext

private enum class Action { LOAD, SEARCH, CONNECT, PAIR, CONFIRM, FORGET }

private const val OFFLINE = "Повторяем подключение каждые 5 секунд."

// Повторяем только подключение после обрыва при чтении страниц. Команды
// плеера, отметки о просмотре и ошибки отдельной карточки сюда не попадают.
internal val LocalReconnect = staticCompositionLocalOf<(() -> Unit)?> { null }

internal fun IOException.connectionLost() =
    this is SocketException || this is SocketTimeoutException || this is EOFException || this is SSLException

@Composable
internal fun Connection(exit: () -> Unit) {
    val context = LocalContext.current
    val vault = remember { DeviceVault(context) }
    var action by remember { mutableStateOf<Action?>(Action.LOAD) }
    var saved by remember { mutableStateOf<Credentials?>(null) }
    var pending by remember { mutableStateOf<Proposal?>(null) }
    var server by remember { mutableStateOf<HomeTransport?>(null) }
    var more by remember { mutableStateOf(false) }
    var revoked by remember { mutableStateOf(false) }
    var address by remember { mutableStateOf("") }
    var message by remember { mutableStateOf("") }
    var unreadable by remember { mutableStateOf(false) }
    var forgetting by remember { mutableStateOf(false) }
    var manual by remember { mutableStateOf(false) }
    var nearby by remember { mutableStateOf(emptyList<NearbyServer>()) }
    var foreground by remember { mutableStateOf(false) }
    var waiting by remember { mutableStateOf(false) }
    val retry = remember { Channel<Unit>(Channel.CONFLATED) }

    LifecycleStartEffect(Unit) {
        foreground = true
        onStopOrDispose { foreground = false }
    }

    LaunchedEffect(action, action != Action.SEARCH || foreground) {
        val task = action ?: return@LaunchedEffect
        if (task == Action.SEARCH && !foreground) return@LaunchedEffect
        waiting = false
        more = false
        message = ""
        try {
            when (task) {
                Action.LOAD -> {
                    saved = withContext(Dispatchers.IO) { vault.read() }
                    action = Action.SEARCH
                    return@LaunchedEffect
                }
                Action.SEARCH -> {
                    val old = saved
                    if (old == null) {
                        nearby = findServers(context)
                    } else {
                        address = old.origin.rawAuthority
                        val keys = awaitServer(old, { findServers(context) }, retry, { waiting = true })
                        waiting = false
                        if (keys.origin != old.origin) withContext(Dispatchers.IO) { vault.save(keys) }
                        saved = keys
                        address = keys.origin.rawAuthority
                        server = HomeTransport(keys)
                    }
                }
                Action.PAIR -> {
                    val origin = homeOrigin(address)
                    pending = withContext(Dispatchers.IO) { HomeTransport.pair(origin) }
                }
                Action.CONNECT, Action.CONFIRM -> {
                    val keys = if (task == Action.CONFIRM) {
                        checkNotNull(pending).credentials
                    } else {
                        val old = checkNotNull(saved)
                        Credentials(homeOrigin(address), old.pin, old.token)
                    }
                    verifyServer(keys)
                    withContext(Dispatchers.IO) { vault.save(keys) }
                    saved = keys
                    pending = null
                    manual = false
                    server = HomeTransport(keys)
                }
                Action.FORGET -> {
                    withContext(Dispatchers.IO) { vault.forget() }
                    forgetting = false
                    unreadable = false
                    revoked = false
                    saved = null
                    nearby = emptyList()
                    address = ""
                    action = Action.SEARCH
                    return@LaunchedEffect
                }
            }
        } catch (e: CancellationException) {
            throw e
        } catch (e: Exception) {
            if (task == Action.LOAD) unreadable = true
            if (e is AccessDenied && pending == null) {
                revoked = true
                manual = false
            }
            message = when {
                task == Action.LOAD -> "Привязку не удалось прочитать. Отзовите доступ на компьютере."
                e is SSLException -> "Не удалось проверить сертификат. Проверьте адрес, дату и ключ сервера."
                e is AccessDenied && pending != null -> "Разрешите доступ на компьютере и повторите ОК на ТВ."
                e is AccessDenied -> ""
                e is IllegalArgumentException -> "Введите домашний IPv4-адрес. Порт можно указать через двоеточие."
                task == Action.PAIR ->
                    "Не удалось подключиться. Проверьте адрес сервера и нажмите «Добавить устройство» на ПК."
                task == Action.SEARCH -> "Не удалось подключиться или сохранить адрес сервера."
                else -> "Не удалось подключиться или сохранить привязку. Проверьте сервер."
            }
        }
        action = null
    }

    server?.let { home ->
        fun reconnect() {
            server = null
            action = Action.SEARCH
        }
        // Восстанавливаем экран только после проверки доступа и только для прежней привязки.
        key(home.progressKey) {
            CompositionLocalProvider(LocalReconnect provides ::reconnect) {
                Catalog(home, exit, reconnect = ::reconnect) {
                    server = null
                    action = Action.FORGET
                }
            }
        }
        return
    }

    fun back() {
        when {
            action == Action.SEARCH -> action = null
            action != null -> return
            forgetting -> forgetting = false
            pending != null -> pending = null
            manual -> manual = false
            else -> more = false
        }
        message = ""
    }

    BackHandler(enabled = pending != null || forgetting || manual || more || action == Action.SEARCH) { back() }
    val start = LocalLaunch.current
    val paired = saved != null
    // При быстром входе не занимаем память второй стеной афиш. Если поиск
    // затянулся, подготовим её до начала затухания, не прерывая поиск.
    val offline = paired && action == Action.SEARCH && waiting
    val searching = paired && action == Action.SEARCH && !offline
    val prepareConnection by remember(start) {
        derivedStateOf { start == null || start.time >= LaunchSequence.PRESS }
    }
    if (action == Action.LOAD || (searching && !prepareConnection)) {
        if (start == null || start.expired) Loading()
        return
    }
    fun enterAddress() {
        action = null
        more = false
        manual = true
        message = ""
    }
    fun choose(item: NearbyServer) {
        address = item.origin.rawAuthority
        action = Action.PAIR
    }
    val proposal = pending
    var updates by remember { mutableStateOf(false) }
    ConnectionLayout(ready = !searching) {
        val first = remember { FocusRequester() }
        val target = Modifier.focusRequester(first)
        val busy = action != null && action != Action.SEARCH
        val only = nearby.singleOrNull()
        when {
            busy -> Heading("Подождите…")
            offline -> {
                Heading("Сервер недоступен")
                Explanation("Запустите Cinplex Server на компьютере. Подключение сохранено.")
                Actions {
                    MenuButton("Повторить", target, Symbol.RETRY, pill = true) { retry.trySend(Unit) }
                    MenuButton("Другие способы", pill = true) {
                        action = null
                        more = true
                    }
                }
                Hint(OFFLINE)
            }
            action == Action.SEARCH -> {
                Heading(if (paired) "Подключаемся…" else "Ищем сервер…")
                Explanation("Запустите Cinplex Server на компьютере в той же сети, что и телевизор.")
                MenuButton("Ввести адрес", target, Symbol.DESKTOP, pill = true) { enterAddress() }
            }
            forgetting || unreadable -> {
                Heading("Забыть сервер?")
                Explanation("Подключение удалится только на этом ТВ. Для нового подключения понадобится сверить код.")
                Actions {
                    if (!unreadable) MenuButton("Отмена", target, pill = true) { back() }
                    MenuButton("Забыть сервер", if (unreadable) target else Modifier, pill = true) {
                        action = Action.FORGET
                    }
                }
            }
            revoked -> {
                Heading("Доступ отозван")
                Explanation(
                    "Нажмите «Добавить устройство» в Cinplex Server на компьютере, чтобы подключить этот ТВ заново."
                )
                MenuButton("Подключить заново", target, pill = true) { forgetting = true }
            }
            proposal != null -> {
                Heading("Сверьте код")
                Text(proposal.code, fontSize = 62.sp, letterSpacing = 9.sp, fontWeight = FontWeight.Bold)
                Explanation(
                    "Если цифры совпадают, нажмите «Код совпадает, разрешить» на ПК. Затем нажмите «Подтвердить» на ТВ."
                )
                Actions {
                    MenuButton("Подтвердить", target, pill = true) { action = Action.CONFIRM }
                    MenuButton("Отменить", pill = true) { back() }
                }
                if (message.isEmpty()) Hint("Если цифры отличаются, отмените запрос на обоих устройствах.")
            }
            manual -> {
                Heading("Адрес сервера")
                if (paired) {
                    Explanation("Адрес в Cinplex Server на ПК — «Настройки» → «Подключение и устройства ТВ».")
                } else {
                    PairingSteps("введите адрес с экрана ПК и нажмите «Подключиться»")
                }
                val connect = remember { FocusRequester() }
                AddressField(address, first, connect) { address = it }
                Spacer(Modifier.height(18.dp))
                Actions {
                    MenuButton("Подключиться", Modifier.focusRequester(connect), pill = true) {
                        action = if (paired) Action.CONNECT else Action.PAIR
                    }
                    MenuButton("К поиску", pill = true) { back() }
                }
            }
            more -> {
                Heading("Подключение")
                Spacer(Modifier.height(18.dp))
                MenuButton("Повторить поиск", target, Symbol.RETRY) { action = Action.SEARCH }
                MenuButton("Ввести адрес", icon = Symbol.DESKTOP) { enterAddress() }
                if (paired) MenuButton("Забыть сервер", next = true) { forgetting = true }
                MenuButton("Вернуться") { back() }
            }
            paired -> {
                Heading(if (message.isEmpty()) "Ваша медиатека" else "Сервер недоступен")
                Explanation("Убедитесь, что на компьютере запущен Cinplex Server.")
                Actions {
                    val retry = message.isNotEmpty()
                    MenuButton(
                        if (retry) "Повторить" else "Подключиться",
                        target,
                        if (retry) Symbol.RETRY else Symbol.DESKTOP,
                        pill = true
                    ) { action = Action.SEARCH }
                    MenuButton("Другие способы", pill = true) { more = true }
                }
                if (message.isEmpty()) Hint("Подключение сохранено на этом ТВ.")
            }
            nearby.isEmpty() -> {
                Heading("Сервер не найден")
                Explanation("Запустите Cinplex Server. Убедитесь, что ТВ и компьютер в одной сети.")
                Actions {
                    MenuButton("Повторить поиск", target, Symbol.RETRY, pill = true) { action = Action.SEARCH }
                    MenuButton("Ввести адрес", pill = true) { enterAddress() }
                }
            }
            only != null -> {
                Heading("Ваша медиатека")
                PairingSteps("нажмите «Подключиться»")
                Actions {
                    MenuButton("Подключиться", target, Symbol.DESKTOP, pill = true) { choose(only) }
                    MenuButton("Другие способы", pill = true) { more = true }
                }
                if (message.isEmpty()) Hint("Найден сервер ${only.name}")
            }
            else -> {
                Heading("Выберите сервер")
                PairingSteps("выберите сервер с тем же именем, что на ПК")
                LazyColumn(Modifier.heightIn(max = 153.dp)) {
                    itemsIndexed(nearby) { i, item ->
                        MenuButton(item.name, if (i == 0) target else Modifier, Symbol.DESKTOP) { choose(item) }
                    }
                    item { MenuButton("Другие способы", icon = Symbol.WIFI) { more = true } }
                }
            }
        }
        if (message.isNotEmpty()) Hint(message)
        if (!BuildConfig.DEBUG && !busy && !manual && !forgetting && proposal == null &&
            (action == null || offline)
        ) {
            MenuButton("Обновления", icon = Symbol.RETRY) { updates = true }
            TvUpdates(updates, automatic = !paired && !unreadable && !revoked) { updates = false }
        }
        if (!busy) {
            LaunchedEffect(action, offline, more, manual, forgetting, proposal, revoked, unreadable) {
                first.requestFocus()
            }
        }
    }
}

@Composable
private fun ConnectionLayout(ready: Boolean, content: @Composable () -> Unit) {
    val start = LocalLaunch.current
    var prepared by remember { mutableStateOf(false) }
    TvLayout {
        PosterWall("Connection") { prepared = true }
        if (prepared && ready) SideEffect { start?.destinationReady = true }
        Box(
            Modifier.fillMaxSize().graphicsLayer { alpha = start?.progress(2160f, 280f) ?: 1f }
        ) {
            TopLine()
            Column(Modifier.align(Alignment.CenterStart).padding(start = 52.dp).width(377.dp)) {
                content()
            }
        }
    }
}

@Composable
private fun Heading(label: String) {
    Text(label, fontWeight = FontWeight.ExtraBold, fontSize = 38.sp, letterSpacing = (-.8).sp)
}

@Composable
private fun PairingSteps(tvAction: String) {
    val emphasis = SpanStyle(fontWeight = FontWeight.Bold, color = Color.White)
    Text(
        buildAnnotatedString {
            withStyle(emphasis) { append("1. На ПК") }
            append(" в Cinplex Server откройте «Настройки» → «Подключение и устройства ТВ» и нажмите ")
            withStyle(emphasis) { append("«Добавить устройство»") }
            append(".\n")
            withStyle(emphasis) { append("2. На ТВ") }
            append(" в течение 3 минут $tvAction.")
        },
        Modifier.padding(top = 14.dp, bottom = 20.dp),
        fontSize = 17.sp,
        lineHeight = 24.sp,
        color = Color.White.copy(alpha = .84f)
    )
}

@Composable
private fun Explanation(text: String) {
    Text(
        text,
        Modifier.padding(top = 14.dp, bottom = 24.dp),
        fontSize = 17.sp,
        lineHeight = 24.sp,
        color = Color.White.copy(alpha = .84f)
    )
}

@Composable
private fun Hint(text: String) {
    Text(text, Modifier.padding(top = 15.dp), fontSize = 13.5.sp, color = Color.White.copy(alpha = .8f))
}

@Composable
private fun Actions(content: @Composable () -> Unit) {
    Row(horizontalArrangement = Arrangement.spacedBy(10.dp)) { content() }
}

@Composable
private fun AddressField(address: String, first: FocusRequester, connect: FocusRequester, change: (String) -> Unit) {
    var focused by remember { mutableStateOf(false) }
    BasicTextField(
        value = address,
        onValueChange = { change(it.take(32)) },
        singleLine = true,
        keyboardOptions = KeyboardOptions(
            keyboardType = KeyboardType.Ascii,
            autoCorrectEnabled = false,
            imeAction = ImeAction.Done
        ),
        keyboardActions = KeyboardActions(onDone = { connect.requestFocus() }),
        textStyle = MaterialTheme.typography.titleLarge.copy(color = Color.White),
        cursorBrush = SolidColor(Lilac),
        modifier = Modifier.width(360.dp)
            .onPreviewKeyEvent {
                val key = it.nativeKeyEvent
                if (key.keyCode != KeyEvent.KEYCODE_DPAD_DOWN) return@onPreviewKeyEvent false
                if (key.action == KeyEvent.ACTION_DOWN) connect.requestFocus()
                true
            }
            .focusRequester(first)
            .onFocusChanged { focused = it.isFocused }
            .border(2.dp, if (focused) Lilac else Color.Gray, androidx.compose.foundation.shape.CircleShape)
            .padding(horizontal = 18.dp, vertical = 12.dp)
    )
}
