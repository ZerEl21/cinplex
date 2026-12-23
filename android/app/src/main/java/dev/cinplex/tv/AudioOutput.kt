package dev.cinplex.tv

import android.content.Context
import android.media.MediaFormat
import android.os.Build
import android.util.Log
import androidx.annotation.OptIn
import androidx.compose.runtime.getValue
import androidx.compose.runtime.mutableStateOf
import androidx.compose.runtime.setValue
import androidx.core.content.edit
import androidx.media3.common.C
import androidx.media3.common.Format
import androidx.media3.common.MimeTypes
import androidx.media3.common.util.UnstableApi
import androidx.media3.common.util.Util
import androidx.media3.exoplayer.CodecParameters
import androidx.media3.exoplayer.DecoderCounters
import androidx.media3.exoplayer.DefaultRenderersFactory
import androidx.media3.exoplayer.ExoPlayer
import androidx.media3.exoplayer.analytics.AnalyticsListener
import androidx.media3.exoplayer.audio.AudioOffloadSupport
import androidx.media3.exoplayer.audio.AudioSink
import androidx.media3.exoplayer.audio.ForwardingAudioSink

internal enum class AudioMode(val title: String) {
    DECODE("Декодирование"),
    PASSTHROUGH("Сквозной вывод");

    fun allowsOutput(mimeType: String?) = this == PASSTHROUGH || mimeType == MimeTypes.AUDIO_RAW

    fun save(context: Context) {
        preferences(context).edit { putString("output", name) }
    }

    companion object {
        private fun preferences(context: Context) = context.getSharedPreferences("audio-v1", Context.MODE_PRIVATE)

        fun read(context: Context) = stored(preferences(context).getString("output", null))

        fun stored(value: String?) = entries.firstOrNull { it.name == value } ?: DECODE
    }
}

// Ограничение относится к выходу рендерера. Сжатые дорожки остаются доступны
// для декодирования через MediaCodec. В сквозном режиме возможности определяет Media3.
@OptIn(UnstableApi::class)
internal open class AudioRenderers(context: Context, protected val mode: AudioMode) : DefaultRenderersFactory(context) {
    override fun buildAudioSink(
        context: Context,
        enableFloatOutput: Boolean,
        enableAudioOutputPlaybackParams: Boolean
    ): AudioSink? {
        val sink = super.buildAudioSink(context, enableFloatOutput, enableAudioOutputPlaybackParams) ?: return null
        if (mode == AudioMode.PASSTHROUGH) return sink
        return object : ForwardingAudioSink(sink) {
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
internal class AudioOutput(val mode: AudioMode, private val journal: ReportJournal? = null) : AnalyticsListener {
    var status by mutableStateOf("")
        private set
    var decoder by mutableStateOf<String?>(null)
        private set

    fun attach(player: ExoPlayer) {
        player.addAnalyticsListener(this)
        // На этой приставке подключены аналоговые стереоколонки, хотя Android
        // указывает HDMI. Запрашиваем сведение у декодера, проверяем результат по AudioTrack.
        if (mode == AudioMode.DECODE && Build.VERSION.SDK_INT >= 32 && isXiaomiBox()) {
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
