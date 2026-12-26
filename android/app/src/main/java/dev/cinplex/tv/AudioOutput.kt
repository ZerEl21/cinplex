package dev.cinplex.tv

import android.content.Context
import android.media.MediaFormat
import android.os.Build
import android.os.SystemClock
import android.util.Log
import androidx.annotation.OptIn
import androidx.compose.runtime.getValue
import androidx.compose.runtime.mutableStateOf
import androidx.compose.runtime.setValue
import androidx.core.content.edit
import androidx.media3.common.C
import androidx.media3.common.Format
import androidx.media3.common.MimeTypes
import androidx.media3.common.audio.ChannelMixingAudioProcessor
import androidx.media3.common.util.UnstableApi
import androidx.media3.common.util.Util
import androidx.media3.exoplayer.CodecParameters
import androidx.media3.exoplayer.DecoderCounters
import androidx.media3.exoplayer.DefaultRenderersFactory
import androidx.media3.exoplayer.ExoPlayer
import androidx.media3.exoplayer.analytics.AnalyticsListener
import androidx.media3.exoplayer.audio.AudioOffloadSupport
import androidx.media3.exoplayer.audio.AudioSink
import androidx.media3.exoplayer.audio.AudioTrackAudioOutputProvider
import androidx.media3.exoplayer.audio.DefaultAudioSink
import androidx.media3.exoplayer.audio.ForwardingAudioSink
import java.nio.ByteBuffer

internal enum class AudioMode(val title: String) {
    DECODE("Декодирование"),
    PASSTHROUGH("Сквозной вывод");

    fun allowsOutput(mimeType: String?) = this == PASSTHROUGH || mimeType == MimeTypes.AUDIO_RAW

    companion object {
        fun stored(value: String?) = entries.firstOrNull { it.name == value } ?: DECODE
    }
}

internal enum class DecodeChannels(val title: String) {
    AUTO("Авто"),
    STEREO("Стерео 2.0");

    companion object {
        fun initial(firstRun: Boolean, xiaomi: Boolean) = if (!firstRun && xiaomi) STEREO else AUTO
    }
}

internal data class AudioSettings(val mode: AudioMode, val channels: DecodeChannels) {
    val stereo get() = mode == AudioMode.DECODE && channels == DecodeChannels.STEREO
    val title get() = if (mode == AudioMode.DECODE) "${mode.title} · ${channels.title}" else mode.title

    fun save(context: Context) {
        preferences(context).edit {
            putString("output", mode.name)
            putString("channels", channels.name)
        }
    }

    companion object {
        private fun preferences(context: Context) = context.getSharedPreferences("audio-v1", Context.MODE_PRIVATE)

        fun stored(output: String?, channels: String?) = AudioSettings(
            AudioMode.stored(output),
            DecodeChannels.entries.firstOrNull { it.name == channels } ?: DecodeChannels.AUTO
        )

        fun read(context: Context) = with(preferences(context)) {
            stored(getString("output", null), getString("channels", null))
        }

        // Только при переходе со старого APK сохраняем прежний запрос стерео на Xiaomi.
        fun initializeChannels(context: Context, firstRun: Boolean) = with(preferences(context)) {
            if (!contains("channels")) {
                val initial = DecodeChannels.initial(firstRun, isXiaomiBox())
                edit { putString("channels", initial.name) }
            }
        }
    }
}

// Ограничение относится к выходу рендерера. Сжатые дорожки остаются доступны
// для декодирования через MediaCodec. В сквозном режиме возможности определяет Media3.
@OptIn(UnstableApi::class)
internal open class AudioRenderers(
    context: Context,
    private val audio: AudioSettings,
    private val journal: ReportJournal?
) : DefaultRenderersFactory(context) {
    private val mode get() = audio.mode

    override fun buildAudioSink(
        context: Context,
        enableFloatOutput: Boolean,
        enableAudioOutputPlaybackParams: Boolean
    ): AudioSink? {
        if (mode == AudioMode.PASSTHROUGH) {
            val provider = AudioTrackAudioOutputProvider.Builder(context).build()
            val direct = DefaultAudioSink.Builder(context)
                .setEnableFloatOutput(enableFloatOutput)
                .setEnableAudioOutputPlaybackParameters(enableAudioOutputPlaybackParams)
                .setAudioOutputProvider(provider)
                .build()
            return Ac3AudioSink(direct, provider, journal)
        }
        val mixer = if (audio.stereo) ChannelMixingAudioProcessor() else null
        val sink = if (mixer != null) {
            DefaultAudioSink.Builder(context)
                .setAudioProcessors(arrayOf(mixer))
                .setEnableAudioOutputPlaybackParameters(enableAudioOutputPlaybackParams)
                .build()
        } else {
            super.buildAudioSink(context, enableFloatOutput, enableAudioOutputPlaybackParams) ?: return null
        }
        return object : ForwardingAudioSink(sink) {
            override fun configure(config: AudioSink.AudioSinkConfig) {
                if (mixer != null) {
                    val format = config.format
                    val count = config.outputChannelMapping?.length() ?: format.channelCount
                    val mask = format.channelMask.takeIf { it.countOneBits() == count }
                        ?: Util.getAudioTrackChannelConfig(count)
                    mixer.putChannelMixingMatrix(stereoMatrix(count, mask))
                }
                super.configure(config)
            }

            override fun supportsFormat(format: Format) =
                mode.allowsOutput(format.sampleMimeType) && super.supportsFormat(format)

            override fun getFormatSupport(format: Format) = if (mode.allowsOutput(format.sampleMimeType)) {
                super.getFormatSupport(format)
            } else {
                AudioSink.SINK_FORMAT_UNSUPPORTED
            }

            override fun getFormatOffloadSupport(format: Format) = AudioOffloadSupport.DEFAULT_UNSUPPORTED
        }
    }
}

@OptIn(UnstableApi::class)
internal class AudioOutput(val settings: AudioSettings, private val journal: ReportJournal? = null) :
    AnalyticsListener {
    val mode get() = settings.mode
    var status by mutableStateOf("")
        private set
    var decoder by mutableStateOf<String?>(null)
        private set

    fun attach(player: ExoPlayer) {
        player.addAnalyticsListener(this)
        // Декодер может учесть метаданные сведения. Для оставшегося многоканального PCM есть микшер.
        if (settings.stereo && Build.VERSION.SDK_INT >= 32) {
            player.setAudioCodecParameters(
                CodecParameters.Builder().setInteger(MediaFormat.KEY_MAX_OUTPUT_CHANNEL_COUNT, 2).build()
            )
        }
    }

    override fun onAudioDecoderInitialized(
        eventTime: AnalyticsListener.EventTime,
        decoderName: String,
        initializedTimestampMs: Long,
        initializationDurationMs: Long
    ) {
        decoder = decoderName
        journal?.event("decoder", "type" to "audio", "decoder" to decoderName, "elapsedMs" to initializationDurationMs)
        Log.i("CinplexAudio", "mode=$mode decoder=$decoderName")
    }

    override fun onAudioDecoderReleased(eventTime: AnalyticsListener.EventTime, decoderName: String) {
        decoder = null
    }

    override fun onAudioTrackInitialized(
        eventTime: AnalyticsListener.EventTime,
        audioTrackConfig: AudioSink.AudioTrackConfig
    ) {
        val encoding = audioTrackConfig.encoding
        val channels = audioTrackConfig.channelConfig.countOneBits()
        val encoded = when {
            Util.isEncodingLinearPcm(encoding) -> null
            encoding == C.ENCODING_AC3 -> "AC-3"
            encoding == C.ENCODING_E_AC3 -> "E-AC-3"
            encoding == C.ENCODING_E_AC3_JOC -> "E-AC-3 JOC"
            encoding == C.ENCODING_DTS_HD -> "DTS-HD"
            encoding == C.ENCODING_DOLBY_TRUEHD -> "TrueHD"
            else -> Util.getEncodingString(encoding).removePrefix("ENCODING_")
        }
        val rate = audioTrackConfig.sampleRate
        status = audioStatus(mode, encoded, channels, rate)
        journal?.event("audioOutput", "output" to (encoded ?: "PCM"), "channels" to channels, "rate" to rate)
        Log.i("CinplexAudio", "mode=$mode output=${encoded ?: "PCM"} channels=$channels rate=$rate")
    }

    override fun onAudioDisabled(eventTime: AnalyticsListener.EventTime, decoderCounters: DecoderCounters) {
        // При смене озвучки рендерер может повторно использовать тот же кодек.
        // Его имя сбрасываем только при onAudioDecoderReleased.
        status = ""
    }
}

internal fun audioStatus(mode: AudioMode, encoded: String?, channels: Int, sampleRate: Int): String {
    val format = when {
        encoded != null -> encoded
        mode == AudioMode.PASSTHROUGH -> "PCM вместо сквозного"
        else -> "PCM"
    }
    return "В Android — $format, $channels кан., $sampleRate Гц"
}

@OptIn(UnstableApi::class)
private class Ac3AudioSink(
    sink: AudioSink,
    private val provider: AudioTrackAudioOutputProvider,
    private val journal: ReportJournal?
) : ForwardingAudioSink(sink) {
    private val restart = Ac3Restart()

    override fun configure(config: AudioSink.AudioSinkConfig) {
        super.configure(config)
        restart.configure(config.format.sampleMimeType)
    }

    override fun flush() {
        super.flush()
        restart.flush(SystemClock.elapsedRealtime())
    }

    override fun handleBuffer(buffer: ByteBuffer, presentationTimeUs: Long, encodedAccessUnitCount: Int): Boolean {
        if (restart.pending) {
            val now = SystemClock.elapsedRealtime()
            val releasing = provider.hasPendingReleases()
            if (restart.shouldWait(now, releasing)) return false
            journal?.event(
                "audioOutput",
                "type" to "ac3Restart",
                "output" to "AC-3",
                "elapsedMs" to now - restart.flushedAt,
                "pending" to releasing
            )
            Log.i("CinplexSeek", "AC3 first buffer after flush ms=${now - restart.flushedAt}")
        }
        return super.handleBuffer(buffer, presentationTimeUs, encodedAccessUnitCount)
    }
}
