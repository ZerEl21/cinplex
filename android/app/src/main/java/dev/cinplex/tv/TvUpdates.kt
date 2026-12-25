package dev.cinplex.tv

import android.content.Context
import android.content.Intent
import android.provider.Settings
import androidx.compose.foundation.background
import androidx.compose.foundation.layout.Arrangement
import androidx.compose.foundation.layout.Column
import androidx.compose.foundation.layout.padding
import androidx.compose.foundation.layout.width
import androidx.compose.foundation.shape.RoundedCornerShape
import androidx.compose.runtime.Composable
import androidx.compose.runtime.LaunchedEffect
import androidx.compose.runtime.getValue
import androidx.compose.runtime.mutableStateOf
import androidx.compose.runtime.remember
import androidx.compose.runtime.rememberCoroutineScope
import androidx.compose.runtime.setValue
import androidx.compose.ui.Modifier
import androidx.compose.ui.focus.FocusRequester
import androidx.compose.ui.focus.focusRequester
import androidx.compose.ui.platform.LocalContext
import androidx.compose.ui.unit.dp
import androidx.compose.ui.unit.sp
import androidx.compose.ui.window.Dialog
import androidx.compose.ui.window.DialogProperties
import androidx.core.content.edit
import androidx.core.net.toUri
import androidx.lifecycle.compose.LifecycleResumeEffect
import androidx.lifecycle.compose.LocalLifecycleOwner
import androidx.tv.material3.Text
import kotlinx.coroutines.CancellationException
import kotlinx.coroutines.Dispatchers
import kotlinx.coroutines.Job
import kotlinx.coroutines.launch
import kotlinx.coroutines.withContext

private val Context.updateSettings get() = getSharedPreferences("updates-v1", Context.MODE_PRIVATE)

internal fun Context.noteFirstRun(): Boolean {
    val preferences = updateSettings
    if (preferences.contains("first")) return false
    preferences.edit { putLong("first", System.currentTimeMillis()) }
    return true
}

// Только экраны меню и подключения создают этот узел. В плеере, в том числе
// на паузе или после возврата с Home, проверок и системных окон нет.
@Composable
internal fun TvUpdates(open: Boolean, automatic: Boolean = true, close: () -> Unit) {
    val context = LocalContext.current
    val lifecycle = LocalLifecycleOwner.current.lifecycle
    val preferences = remember { context.updateSettings }
    val scope = rememberCoroutineScope()
    var enabled by remember { mutableStateOf(preferences.getBoolean("auto", true)) }
    var resumed by remember { mutableStateOf(false) }
    var permitted by remember { mutableStateOf(false) }
    var available by remember { mutableStateOf<TvRelease?>(null) }
    var message by remember { mutableStateOf("") }
    var job by remember { mutableStateOf<Job?>(null) }
    var installing by remember { mutableStateOf(false) }
    val visible = open || available != null
    val busy = job != null || installing
    LifecycleResumeEffect(Unit) {
        resumed = true
        permitted = runCatching { context.packageManager.canRequestPackageInstalls() }.getOrDefault(false)
        onPauseOrDispose { resumed = false }
    }

    fun install(release: TvRelease, auto: Boolean) {
        if (busy || !resumed) return
        if (!permitted) {
            try {
                context.startActivity(
                    Intent(Settings.ACTION_MANAGE_UNKNOWN_APP_SOURCES, "package:${context.packageName}".toUri())
                )
            } catch (_: RuntimeException) {
                message = "В настройках Android разрешите установку приложений из Cinplex."
            }
            return
        }
        installing = true
        message = "Загружаем и проверяем обновление…"
        job = scope.launch {
            try {
                message = release.install(context, lifecycle, auto).message
            } catch (e: CancellationException) {
                throw e
            } catch (_: Exception) {
                message = "Обновление не установлено. Проверьте доступ к GitHub и разрешение Android."
            } finally {
                installing = false
                job = null
            }
        }
    }

    suspend fun checkRelease(): TvRelease? = withContext(Dispatchers.IO) { TvRelease.latest() }

    val intro = LocalLaunch.current != null
    LaunchedEffect(automatic, resumed, enabled, intro, open) {
        if (!automatic || !resumed || !enabled || intro || visible || busy) return@LaunchedEffect
        val now = System.currentTimeMillis()
        if (!updateDue(preferences.getLong("first", now), preferences.getLong("last", 0), now)) return@LaunchedEffect
        val release = try {
            checkRelease()
        } catch (e: CancellationException) {
            throw e
        } catch (_: Exception) {
            null // Нет интернета или ещё нет релиза. Запуск медиатеки не зависит от GitHub.
        }
        preferences.edit { putLong("last", System.currentTimeMillis()) }
        if (release != null && !open && resumed && enabled) {
            available = release
            if (permitted) install(release, auto = true)
        }
    }
    if (!visible) return

    fun dismiss() {
        job?.cancel()
        available = null
        message = ""
        close()
    }
    Dialog(onDismissRequest = ::dismiss, properties = DialogProperties(usePlatformDefaultWidth = false)) {
        Column(
            Modifier.width(420.dp).background(Night, RoundedCornerShape(16.dp)).padding(24.dp),
            verticalArrangement = Arrangement.spacedBy(6.dp)
        ) {
            val release = available
            val focus = remember { FocusRequester() }
            Text("Cinplex · ${BuildConfig.VERSION_NAME}", fontSize = 25.sp)
            Text(
                message.ifEmpty {
                    when {
                        release != null && !permitted ->
                            "Версия ${release.version}. Разрешите установку из Cinplex и вернитесь к обновлению."
                        release != null -> "Доступна новая версия ${release.version}."
                        enabled -> "Проверяем GitHub раз в сутки со второго дня. Android может запросить подтверждение."
                        else -> "Проверка обновлений только по кнопке."
                    }
                },
                fontSize = 15.sp,
                lineHeight = 20.sp
            )
            if (!busy) {
                val label = when {
                    release == null -> "Проверить обновления"
                    permitted -> "Обновить до ${release.version}"
                    else -> "Разрешить установку"
                }
                MenuButton(label, Modifier.focusRequester(focus), Symbol.RETRY) {
                    if (release != null) {
                        install(release, auto = false)
                    } else {
                        message = "Проверяем обновления…"
                        job = scope.launch {
                            try {
                                available = checkRelease()
                                message = if (available == null) "Установлена последняя версия." else ""
                            } catch (e: CancellationException) {
                                throw e
                            } catch (_: Exception) {
                                message = "Не удалось получить обновление из GitHub."
                            } finally {
                                job = null
                            }
                        }
                    }
                }
                MenuButton("Автообновление", value = if (enabled) "Вкл." else "Выкл.") {
                    enabled = !enabled
                    preferences.edit { putBoolean("auto", enabled) }
                    message = ""
                }
            }
            MenuButton(
                if (busy) "Отменить" else "Закрыть",
                if (busy) Modifier.focusRequester(focus) else Modifier
            ) { dismiss() }
            LaunchedEffect(busy, permitted) { focus.requestFocus() }
        }
    }
}
