package dev.cinplex.tv

import kotlinx.coroutines.CoroutineScope
import kotlinx.coroutines.Deferred
import kotlinx.coroutines.async
import kotlinx.coroutines.delay

internal class ArtworkBudget(heapBytes: Long) {
    private val total = minOf(heapBytes * 3 / 10, 112L * 1024 * 1024)
    val photos = (total * 5 / 7).toInt()
    val tiles = total.toInt() - photos

    // Увеличение кеша не должно менять разрешение и пик декодирования одного кадра.
    val maxPhotoPixels = minOf(3840 * 2160L, heapBytes / 8 / 6).toInt()
}

// Управление из потока интерфейса. Запрос живёт в области шапки, поэтому при
// смене фокуса можно передать уже начатое чтение от предзагрузки к показу.
internal class BackdropRequests<T : Any>(
    private val scope: CoroutineScope,
    private val cached: (String) -> T?,
    private val read: suspend (String) -> T?
) {
    private class Request<T>(val url: String, val result: Deferred<T?>)
    private var active: Request<T>? = null

    fun focus(url: String?) {
        if (active?.url != url) cancel()
    }

    fun cancel() {
        active?.result?.cancel()
        active = null
    }

    suspend fun selected(url: String, settle: Boolean): T? {
        cached(url)?.let { return it }
        if (settle && active?.url != url) delay(45)
        return get(url)
    }

    // Только после готовности выбранной сцены. Уточнение адреса второго
    // соседа не должно заново запускать загрузку первого.
    suspend fun warm(urls: List<String>) {
        val started = active?.url
        if (started != null && started in urls) get(started) else cancel()
        for (url in urls) {
            if (url != started && cached(url) == null) get(url)
        }
    }

    private suspend fun get(url: String): T? {
        val request = active ?: Request(url, scope.async { read(url) }).also { active = it }
        check(request.url == url)
        try {
            return request.result.await()
        } finally {
            if (active === request && request.result.isCompleted) active = null
        }
    }
}
