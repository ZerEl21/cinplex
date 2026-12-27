package dev.cinplex.tv

import android.content.Context
import android.net.ConnectivityManager
import android.net.NetworkCapabilities
import android.os.Build
import androidx.annotation.OptIn
import androidx.media3.common.Player
import androidx.media3.common.util.UnstableApi
import androidx.media3.exoplayer.ExoPlayer

internal fun ReportJournal.device(context: Context) {
    val caps = try {
        context.getSystemService(ConnectivityManager::class.java)?.let { it.getNetworkCapabilities(it.activeNetwork) }
    } catch (_: SecurityException) {
        null
    }
    val network = when {
        caps?.hasTransport(NetworkCapabilities.TRANSPORT_WIFI) == true -> "Wi-Fi"
        caps?.hasTransport(NetworkCapabilities.TRANSPORT_ETHERNET) == true -> "Ethernet"
        else -> "Unknown"
    }
    event(
        "device",
        "model" to Build.MODEL,
        "android" to Build.VERSION.SDK_INT,
        "version" to BuildConfig.VERSION_NAME,
        "build" to BuildConfig.BUILD_STAMP.toLong(),
        "heapMiB" to NetworkBuffer.heapMiB,
        "network" to network,
        "signal" to if (Build.VERSION.SDK_INT >= 29) caps?.signalStrength?.takeUnless { it == Int.MIN_VALUE } else null
    )
}

internal fun ReportJournal.source(
    video: Video,
    network: NetworkBuffer,
    audio: AudioMode,
    hdr: HdrPlayback,
    position: Long
) {
    lastVariant = video.variantId.takeIf { video.montage == null }
    received.set(0)
    consumed.set(0)
    reads.set(0)
    blocks.set(0)
    val info = video.analysis
    event(
        "video",
        "positionMs" to position,
        "container" to if (video.montage != null) "Blu-ray" else info?.container,
        "codec" to info?.codec,
        "width" to info?.width,
        "height" to info?.height,
        "bitrate" to video.totalBitRate,
        "fpsMilli" to info?.fps?.times(1000)?.toLong(),
        "dv" to info?.dvProfile,
        "layer" to info?.dvLayer,
        "hdr10" to info?.hdr10,
        "plus" to info?.hdr10Plus,
        "compatibility" to hdr.decoderAnalysis?.confirmedDv7?.let(hdr.dv7::convert),
        "mode" to audio.name,
        "blockKiB" to network.block.kib,
        "bufferMiB" to network.targetMiB
    )
}

// У повторного запуска звука своя причина. Даже если Media3 пришлёт два
// уведомления, команду учитываем один раз. Время монотонное, как у Media3.
internal class AudioStart(start: Long) {
    data class Measurement(val type: String, val elapsedMs: Long, val seek: Long?)

    private var since = start
    private var cause: String? = "start"
    private var transition: Long? = null

    fun expect(type: String?, now: Long, seek: Long? = null) {
        since = now
        cause = type
        transition = seek
    }

    fun advancing(now: Long, dispatched: Long = 0): Measurement? {
        val type = cause ?: return null
        if (now < since || transition != null && now < dispatched) return null
        cause = null
        return Measurement(type, now - since, transition)
    }
}

// Счётчик байтов охватывает весь интервал. Если загрузка или просмотр
// останавливались даже между двумя замерами, интервал нельзя считать целиком.
internal class BufferActivity {
    private var continuous = false

    fun interrupt() {
        continuous = false
    }

    fun sample(active: Boolean): Boolean {
        val full = active && continuous
        continuous = active
        return full
    }
}

// Не требуем от зрителя отметки. После начала движения учитываем также
// зависание в READY. Пауза, выбор HDR и переход сбрасывают наблюдение.
internal class StallWatch {
    private var previous: Long? = null
    private var moving = false
    private var stopped: Long? = null
    private var reported = false

    fun sample(journal: ReportJournal, now: Long, position: Long, buffered: Long, expected: Boolean) {
        val last = previous
        previous = if (expected) position else null
        if (!expected || last == null || position != last) {
            val since = stopped
            if (reported && since != null && expected) {
                journal.event("resumed", "positionMs" to position, "elapsedMs" to now - since)
            }
            stopped = null
            reported = false
            moving = expected && last != null && position > last
        } else if (moving) {
            val since = stopped ?: now
            stopped = since
            if (!reported && now - since >= 500) {
                journal.event("stall", "positionMs" to position, "bufferMs" to buffered)
                reported = true
            }
        }
    }
}

@OptIn(UnstableApi::class)
internal class PlaybackReport(private val journal: ReportJournal, private val metrics: Measurements) {
    private val watch = StallWatch()
    private var last = 0L

    fun sample(player: ExoPlayer, now: Long, switching: Boolean) {
        val position = player.currentPosition
        val buffered = player.totalBufferedDuration
        val expected = player.playWhenReady && !metrics.pending && !switching && player.playerError == null &&
            player.playbackSuppressionReason == Player.PLAYBACK_SUPPRESSION_REASON_NONE &&
            player.playbackState in Player.STATE_BUFFERING..Player.STATE_READY
        watch.sample(journal, now, position, buffered, expected)
        val active = expected && player.isPlaying && player.isLoading
        if (!active) metrics.filling.interrupt()
        if (last == 0L) last = now
        val span = now - last
        if (span < 1000) return
        last = now
        val runtime = Runtime.getRuntime()
        val stats = metrics.stats.playbackStats
        val bytes = journal.received.getAndSet(0)
        val sound = player.audioFormat
        journal.event(
            "sample",
            "type" to if (metrics.filling.sample(active)) "filling" else "mixed",
            "elapsedMs" to span,
            "positionMs" to position,
            "bufferMs" to buffered,
            "state" to player.playbackState,
            "codec" to sound?.sampleMimeType?.substringAfter('/'),
            "channels" to sound?.channelCount,
            "decoder" to metrics.videoDecoder,
            "playing" to player.isPlaying,
            "paused" to !player.playWhenReady,
            "suppressed" to player.playbackSuppressionReason,
            "loading" to player.isLoading,
            "bytes" to bytes,
            "speedMbps" to bytes * 8 / span / 1000,
            "playerBytes" to journal.consumed.getAndSet(0),
            "reads" to journal.reads.getAndSet(0),
            "blocks" to journal.blocks.getAndSet(0),
            "usedMiB" to ((runtime.totalMemory() - runtime.freeMemory()) shr 20),
            "dropped" to metrics.dropped,
            "rebuffers" to stats?.totalRebufferCount,
            "rebufferMs" to stats?.totalRebufferTimeMs,
            "pending" to (switching || metrics.pending),
            "seek" to metrics.seeks.takeIf { metrics.pending },
            *metrics.readiness()
        )
    }
}
