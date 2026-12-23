package dev.cinplex.tv

import android.content.Context
import android.net.nsd.NsdManager
import android.net.nsd.NsdServiceInfo
import android.os.Build
import java.net.Inet4Address
import kotlinx.coroutines.CompletableDeferred
import kotlinx.coroutines.channels.Channel
import kotlinx.coroutines.withTimeoutOrNull

// В Android 8–13 одновременно может быть активен только один resolveService.
// Сериализуем запросы и ограничиваем время жизни каждого поиска.
@Suppress("DEPRECATION")
internal suspend fun findServers(context: Context): List<NearbyServer> {
    val manager = context.getSystemService(NsdManager::class.java) ?: return emptyList()
    val queue = Channel<NsdServiceInfo>(16)
    val lost = java.util.concurrent.ConcurrentHashMap.newKeySet<String>()
    val listener = object : NsdManager.DiscoveryListener {
        override fun onDiscoveryStarted(type: String) = Unit
        override fun onDiscoveryStopped(type: String) {
            queue.close()
        }
        override fun onStartDiscoveryFailed(type: String, error: Int) {
            queue.close()
        }
        override fun onStopDiscoveryFailed(type: String, error: Int) = Unit
        override fun onServiceLost(service: NsdServiceInfo) {
            if (validService(service.serviceType, service.serviceName)) lost.add(service.serviceName)
        }

        override fun onServiceFound(service: NsdServiceInfo) {
            if (validService(service.serviceType, service.serviceName)) {
                lost.remove(service.serviceName)
                queue.trySend(service)
            }
        }
    }
    val found = linkedSetOf<NearbyServer>()
    try {
        manager.discoverServices(SERVICE_TYPE, NsdManager.PROTOCOL_DNS_SD, listener)
        withTimeoutOrNull(5500L) {
            while (found.size < 8) {
                val wait = if (found.isEmpty()) 5500L else 700L
                val service = withTimeoutOrNull(wait) { queue.receiveCatching().getOrNull() } ?: break
                val resolved = CompletableDeferred<NsdServiceInfo?>()
                val resolver = object : NsdManager.ResolveListener {
                    override fun onResolveFailed(serviceInfo: NsdServiceInfo, error: Int) {
                        resolved.complete(null)
                    }

                    override fun onServiceResolved(serviceInfo: NsdServiceInfo) {
                        resolved.complete(serviceInfo)
                    }
                }
                manager.resolveService(service, resolver)
                val info = try {
                    withTimeoutOrNull(1800L) { resolved.await() }
                } finally {
                    if (!resolved.isCompleted && Build.VERSION.SDK_INT >= 34) {
                        runCatching { manager.stopServiceResolution(resolver) }
                    }
                } ?: continue
                if (service.serviceName != info.serviceName) continue
                val hosts = if (Build.VERSION.SDK_INT >= 34) info.hostAddresses else listOfNotNull(info.host)
                for (host in hosts.filterIsInstance<Inet4Address>()) {
                    discovered(info.serviceName, host, info.port)?.let { found.add(it) }
                    if (found.size == 8) break
                }
            }
        }
    } catch (_: SecurityException) {
        // Вручную можно подключиться даже при ограничении NSD.
    } catch (_: IllegalArgumentException) {
        // Отказ системного сервиса при смене сети.
    } finally {
        queue.cancel()
        runCatching { manager.stopServiceDiscovery(listener) }
    }
    return found.filterNot { it.name in lost }
}
