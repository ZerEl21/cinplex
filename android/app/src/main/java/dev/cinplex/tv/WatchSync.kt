package dev.cinplex.tv

import com.google.gson.Gson
import com.google.gson.JsonParseException
import java.io.File
import java.io.IOException
import java.nio.file.Files
import java.nio.file.StandardCopyOption
import kotlinx.coroutines.CoroutineScope
import kotlinx.coroutines.CoroutineStart
import kotlinx.coroutines.Dispatchers
import kotlinx.coroutines.SupervisorJob
import kotlinx.coroutines.launch
import kotlinx.coroutines.sync.Mutex
import kotlinx.coroutines.sync.withLock
import kotlinx.coroutines.withContext

internal val SESSION_ID = Regex("[a-f0-9]{8}(-[a-f0-9]{4}){3}-[a-f0-9]{12}")

internal data class WatchSession(val variant: Long, val id: String, val positionMs: Long)

internal val Video.version get() = montage?.version ?: uri.substringAfterLast('/')

internal data class WatchUpdate(
    val variant: Long,
    val session: String,
    val sequence: Long,
    val positionMs: Long,
    val durationMs: Long,
    val event: String
)

internal interface WatchTransport {
    fun start(variant: Long, version: String): WatchSession
    fun report(update: WatchUpdate)
}

// В noBackupFilesDir остаётся только последнее неподтверждённое сообщение на
// вариант. Каталог зависит от ключа сервера и привязки, не от адреса DHCP.
internal class WatchSync(private val folder: File, private val transport: WatchTransport) {
    private val json = Gson()

    private fun file(variant: Long) = File(folder, "$variant.json")

    private suspend fun <T> storage(block: () -> T) = disk.withLock { withContext(Dispatchers.IO) { block() } }

    private fun read(variant: Long): WatchUpdate? {
        val target = file(variant)
        if (!target.exists()) return null
        val update = try {
            json.fromJson(target.readText(), WatchUpdate::class.java)
        } catch (_: JsonParseException) {
            null
        }
        if (update != null && update.variant == variant && update.sequence > 0 &&
            SESSION_ID.matches(update.session.orEmpty()) && update.event in setOf("save", "exit", "ended", "stop")
        ) {
            return update
        }
        target.delete()
        return null
    }

    // Входим в очередь диска до возврата из обработчика пульта. Короутина
    // переживает закрытие плеера, запись новой позиции не ждёт ответа сети.
    fun enqueue(update: WatchUpdate) = writer.launch(start = CoroutineStart.UNDISPATCHED) {
        try {
            storage {
                folder.mkdirs()
                val tmp = File(folder, "${update.variant}.tmp")
                tmp.outputStream().use {
                    it.write(json.toJson(update).encodeToByteArray())
                    it.fd.sync()
                }
                Files.move(
                    tmp.toPath(),
                    file(update.variant).toPath(),
                    StandardCopyOption.ATOMIC_MOVE,
                    StandardCopyOption.REPLACE_EXISTING
                )
            }
            network.withLock { send(update.variant, update) }
        } catch (_: IOException) {
            // Следующая точка, повторное подключение или открытие файла повторят отправку.
        }
    }

    private suspend fun send(variant: Long, expected: WatchUpdate? = null) {
        val update = storage { read(variant) } ?: return
        if (expected != null && update != expected) return
        withContext(Dispatchers.IO) { transport.report(update) }
        storage {
            if (read(variant) == update) file(variant).delete()
        }
    }

    suspend fun flush(variant: Long) = network.withLock { send(variant) }

    suspend fun retry() {
        val ids = storage {
            folder.list().orEmpty().filter {
                it.endsWith(".json")
            }.mapNotNull { it.removeSuffix(".json").toLongOrNull() }
        }
        for (variant in ids) flush(variant)
    }

    suspend fun begin(variant: Long, video: Video): Video = network.withLock {
        send(variant)
        val session = withContext(Dispatchers.IO) { transport.start(variant, video.version) }
        video.copy(session = session)
    }

    // Устанавливаем конкретное состояние. Ручную команду не повторяем
    // после потери связи и не подменяем снятие отметки началом просмотра.
    suspend fun setWatched(api: ClientApi, variant: Long, video: Video, watched: Boolean) {
        val session = checkNotNull(begin(variant, video).session)
        withContext(Dispatchers.IO) {
            transport.report(WatchUpdate(variant, session.id, 1, 0, 0, if (watched) "ended" else "unwatched"))
            // report допускает 409 при смене сеанса. Показываем только подтверждённую отметку.
            val details = api.variant(variant).details
            val expected = if (watched) WatchProgress(0, true) else null
            if (!details.supportsProgress || details.progress != expected) throw IOException()
        }
    }

    companion object {
        // Сериализуем и при пересоздании экрана или смене IP.
        // UNDISPATCHED синхронно занимает очередь. Отличающийся диспетчер
        // в storage гарантирует переход с потока пульта на IO даже без конкуренции.
        private val writer = CoroutineScope(SupervisorJob() + Dispatchers.Default)
        private val disk = Mutex()
        private val network = Mutex()
    }
}
