package dev.cinplex.tv

import java.io.IOException
import java.net.Inet4Address
import java.net.URI
import kotlinx.coroutines.CompletableDeferred
import kotlinx.coroutines.Dispatchers
import kotlinx.coroutines.Job
import kotlinx.coroutines.channels.Channel
import kotlinx.coroutines.channels.ReceiveChannel
import kotlinx.coroutines.coroutineScope
import kotlinx.coroutines.isActive
import kotlinx.coroutines.launch
import kotlinx.coroutines.withContext
import kotlinx.coroutines.withTimeoutOrNull

internal const val SERVICE_TYPE = "_cinplex._tcp"
internal const val RETRY_INTERVAL_MS = 5000L
private val instanceName = Regex("Cinplex-[A-F0-9]{8}")

internal data class NearbyServer(val name: String, val origin: URI)

internal fun validService(type: String, name: String): Boolean =
    type.trim('.').lowercase().removeSuffix(".local") == SERVICE_TYPE && instanceName.matches(name)

internal fun discovered(name: String, address: Inet4Address, port: Int): NearbyServer? {
    // SRV содержит фактический порт HTTPS. Как и новый IP, он лишь кандидат для проверки ключа.
    if (!instanceName.matches(name) || !address.isSiteLocalAddress || port !in 1024..65535) return null
    return NearbyServer(name, homeOrigin("${address.hostAddress}:$port"))
}

internal suspend fun verifyServer(keys: Credentials) {
    withContext(Dispatchers.IO) {
        ClientApi(HomeTransport(keys, checking = true)).checkServer()
    }
}

// Пока NSD разрешает объявление, прямую проверку можно повторять независимо.
// Отсчёт идёт от начала попытки. Пульт будит цикл сразу, без очереди запросов.
internal suspend fun awaitServer(
    saved: Credentials,
    search: suspend () -> List<NearbyServer>,
    retry: ReceiveChannel<Unit>,
    waiting: () -> Unit,
    interval: Long = RETRY_INTERVAL_MS,
    verify: suspend (Credentials) -> Unit = ::verifyServer
): Credentials = coroutineScope {
    val connected = CompletableDeferred<Credentials>()
    val attempts = launch {
        var discovery: Job? = null
        var check: Job? = null
        while (isActive) {
            // До первого сбоя идёт только проверка адреса. С началом поиска
            // освобождаем прямую проверку для следующего нажатия пульта.
            if (check?.isActive != true || check == discovery) {
                check = launch {
                    try {
                        val keys = reconnect(saved, {
                            waiting()
                            if (discovery?.isActive == true) return@reconnect emptyList()
                            discovery = coroutineContext[Job]
                            search()
                        }, verify)
                        connected.complete(keys)
                    } catch (e: AccessDenied) {
                        connected.completeExceptionally(e)
                    } catch (_: IOException) {
                        // Следующий такт или ОК запустит новую проверку.
                    }
                }
            }
            withTimeoutOrNull(interval) { retry.receive() }
        }
    }
    try {
        connected.await()
    } finally {
        attempts.cancel()
    }
}

// Объявления не удостоверяют сервер. В новое расположение всегда переносим
// сохранённый pin. Отказ уже проверенного сервера прекращает поиск.
internal suspend fun reconnect(
    saved: Credentials,
    search: suspend () -> List<NearbyServer>,
    verify: suspend (Credentials) -> Unit = ::verifyServer
): Credentials {
    try {
        verify(saved)
        return saved
    } catch (e: AccessDenied) {
        throw e
    } catch (_: IOException) {
        // По старому адресу может быть уже другой узел.
    }
    return findVerified(saved, search(), verify)
}

private suspend fun findVerified(
    saved: Credentials,
    candidates: List<NearbyServer>,
    verify: suspend (Credentials) -> Unit
): Credentials {
    val origins = candidates.map { it.origin }.distinct().take(8)
    if (origins.isEmpty()) throw IOException()
    return coroutineScope {
        val results = Channel<Result<Credentials>>(origins.size)
        val checks = origins.map { origin ->
            launch {
                val keys = Credentials(origin, saved.pin, saved.token)
                try {
                    verify(keys)
                    results.send(Result.success(keys))
                } catch (e: IOException) {
                    results.send(Result.failure(e))
                }
            }
        }
        try {
            repeat(checks.size) {
                val answer = results.receive()
                answer.getOrNull()?.let { return@coroutineScope it }
                val error = answer.exceptionOrNull()
                if (error is AccessDenied) throw error
            }
            throw IOException()
        } finally {
            checks.forEach { it.cancel() }
        }
    }
}
