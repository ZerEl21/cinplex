package dev.cinplex.tv

import android.content.Context
import android.hardware.display.DisplayManager
import android.media.MediaCodecInfo.CodecProfileLevel
import android.media.MediaCrypto
import android.os.Build
import android.os.Handler
import android.os.SystemClock
import android.util.Log
import android.view.Display
import android.view.Surface
import androidx.annotation.OptIn
import androidx.media3.common.C
import androidx.media3.common.Format
import androidx.media3.common.MimeTypes
import androidx.media3.common.PlaybackException
import androidx.media3.common.util.UnstableApi
import androidx.media3.decoder.DecoderInputBuffer
import androidx.media3.exoplayer.ExoPlayer
import androidx.media3.exoplayer.Renderer
import androidx.media3.exoplayer.audio.AudioSink
import androidx.media3.exoplayer.audio.AudioTrackAudioOutputProvider
import androidx.media3.exoplayer.audio.DefaultAudioSink
import androidx.media3.exoplayer.audio.ForwardingAudioSink
import androidx.media3.exoplayer.mediacodec.MediaCodecAdapter
import androidx.media3.exoplayer.mediacodec.MediaCodecInfo
import androidx.media3.exoplayer.mediacodec.MediaCodecSelector
import androidx.media3.exoplayer.mediacodec.MediaCodecUtil
import androidx.media3.exoplayer.video.MediaCodecVideoRenderer
import androidx.media3.exoplayer.video.VideoRendererEventListener
import java.nio.ByteBuffer

internal fun isXiaomiBox() = Build.VERSION.SDK_INT == 34 && Build.DEVICE == "jaws" && Build.MODEL == "MiTV-AFKR0"

@OptIn(UnstableApi::class)
internal fun videoPlayerBuilder(
    context: Context,
    video: Video,
    hdr: HdrPlayback,
    audio: AudioSettings
): ExoPlayer.Builder {
    val xiaomi = isXiaomiBox()
    if (video.name.endsWith(".mkv", true) && (xiaomi || video.analysis?.dolbyVision == true)) {
        return ExoPlayer.Builder(context, MovieRenderers(context, xiaomi, video.analysis, hdr, audio))
    }
    return ExoPlayer.Builder(context, AudioRenderers(context, audio))
}

@Suppress("DEPRECATION")
private fun Context.hdrTypes(): IntArray {
    val display = getSystemService(DisplayManager::class.java)?.getDisplay(Display.DEFAULT_DISPLAY)
        ?: return intArrayOf()
    if (Build.VERSION.SDK_INT >= 34) return display.mode.supportedHdrTypes
    return display.hdrCapabilities?.supportedHdrTypes ?: intArrayOf()
}

@OptIn(UnstableApi::class)
private class MovieRenderers(
    context: Context,
    private val xiaomi: Boolean,
    private val analysis: Analysis?,
    private val hdr: HdrPlayback,
    audio: AudioSettings
) : AudioRenderers(context, audio) {
    override fun buildAudioSink(
        context: Context,
        enableFloatOutput: Boolean,
        enableAudioOutputPlaybackParams: Boolean
    ): AudioSink? {
        if (!xiaomi || mode == AudioMode.DECODE) {
            return super.buildAudioSink(context, enableFloatOutput, enableAudioOutputPlaybackParams)
        }
        val provider = AudioTrackAudioOutputProvider.Builder(context).build()
        val sink = DefaultAudioSink.Builder(context)
            .setEnableFloatOutput(enableFloatOutput)
            .setEnableAudioOutputPlaybackParameters(enableAudioOutputPlaybackParams)
            .setAudioOutputProvider(provider)
            .build()
        return XiaomiAudioSink(sink, provider)
    }

    override fun buildVideoRenderers(
        context: Context,
        extensionRendererMode: Int,
        mediaCodecSelector: MediaCodecSelector,
        enableDecoderFallback: Boolean,
        eventHandler: Handler,
        eventListener: VideoRendererEventListener,
        allowedVideoJoiningTimeMs: Long,
        out: ArrayList<Renderer>
    ) {
        val dolbyVision = Display.HdrCapabilities.HDR_TYPE_DOLBY_VISION in context.hdrTypes()
        val builder = MediaCodecVideoRenderer.Builder(context)
            .setCodecAdapterFactory(codecAdapterFactory)
            .setMediaCodecSelector(mediaCodecSelector)
            .setAllowedJoiningTimeMs(allowedVideoJoiningTimeMs)
            .setEnableDecoderFallback(dolbyVision || enableDecoderFallback)
            .setEventHandler(eventHandler)
            .setEventListener(eventListener)
            .setMaxDroppedFramesToNotify(MAX_DROPPED_VIDEO_FRAME_COUNT_TO_NOTIFY)
        out.add(HdrRenderer(builder, context, xiaomi, analysis, hdr, eventHandler))
    }
}

@OptIn(UnstableApi::class)
private class HdrRenderer(
    builder: Builder,
    private val context: Context,
    private val xiaomi: Boolean,
    private val analysis: Analysis?,
    private val hdr: HdrPlayback,
    private val events: Handler
) : MediaCodecVideoRenderer(builder) {
    private var applied = 0
    private var options: HdrOptions? = null
    private var plusDecoder: String? = null
    private val converter by lazy(LazyThreadSafetyMode.NONE) { FelConverter.create() }
    private var target: Format? = null
    private var converting = false

    override fun handleMessage(messageType: Int, message: Any?) {
        super.handleMessage(messageType, message)
        if (messageType == Renderer.MSG_SET_VIDEO_OUTPUT) {
            // Подтверждение после обработки сообщения в потоке Media3, включая снятие поверхности.
            events.post { hdr.attached(message as? Surface) }
        }
    }

    override fun onPositionReset(positionUs: Long, joining: Boolean, sampleStreamIsResetToKeyFrame: Boolean) {
        if (sampleStreamIsResetToKeyFrame && applied != hdr.request.id) {
            releaseCodec()
            applied = hdr.request.id
        }
        super.onPositionReset(positionUs, joining, sampleStreamIsResetToKeyFrame)
    }

    override fun getDecoderInfos(
        selector: MediaCodecSelector,
        format: Format,
        requiresSecureDecoder: Boolean
    ): List<MediaCodecInfo> {
        options = null
        plusDecoder = null
        target = null
        val defaults = super.getDecoderInfos(selector, format, requiresSecureDecoder)
        if (requiresSecureDecoder || format.sampleMimeType != MimeTypes.VIDEO_DOLBY_VISION) return defaults
        val profile = when {
            format.codecs?.startsWith("dvhe.07.") == true -> 7
            format.codecs?.startsWith("dvhe.08.") == true -> 8
            else -> return defaults
        }
        val types = context.hdrTypes()
        if (Display.HdrCapabilities.HDR_TYPE_DOLBY_VISION !in types) return defaults
        // Media3 #3486. На этой модели штатная фильтрация убирает рабочий декодер DV7.
        val tested = if (xiaomi && profile == 7) {
            selector.getDecoderInfos(MimeTypes.VIDEO_DOLBY_VISION, false, false)
                .firstOrNull { it.name == "c2.amlogic.dolby-vision.dav1.decoder" }
        } else {
            null
        }
        // Сохраняем поведение 6.10 и до завершения анализа файла.
        val auto = if (tested == null) defaults else listOf(tested) + defaults.filterNot { it.name == tested.name }
        val info = analysis ?: return auto
        val color = format.colorInfo
        if ((info.width != null && format.width != Format.NO_VALUE && info.width != format.width) ||
            (info.height != null && format.height != Format.NO_VALUE && info.height != format.height) ||
            color?.colorRange == C.COLOR_RANGE_FULL ||
            (color != null && color.colorSpace != Format.NO_VALUE && color.colorSpace != C.COLOR_SPACE_BT2020) ||
            (color != null && color.colorTransfer != Format.NO_VALUE && color.colorTransfer != C.COLOR_TRANSFER_ST2084)
        ) {
            return auto
        }
        val hevc = MediaCodecUtil.getAlternativeDecoderInfosFilteredByFormatSupport(
            context,
            selector,
            format,
            false,
            false
        ).filter { it.mimeType == MimeTypes.VIDEO_H265 && it.hardwareAccelerated }
        if (hevc.isEmpty()) return auto
        val plusDisplay = Build.VERSION.SDK_INT >= 29 && Display.HdrCapabilities.HDR_TYPE_HDR10_PLUS in types
        val plus = if (Build.VERSION.SDK_INT >= 29 && info.hdr10Plus && plusDisplay) {
            hevc.firstOrNull { codec ->
                codec.profileLevels.any { it.profile == CodecProfileLevel.HEVCProfileMain10HDR10Plus }
            }
        } else {
            null
        }
        val base = info.baseMode(
            profile,
            Display.HdrCapabilities.HDR_TYPE_HDR10 in types,
            plusDisplay,
            plus != null
        ) ?: return auto
        plusDecoder = plus?.name
        val baseDecoder = plus ?: hevc.first()
        val request = hdr.request
        if (info.confirmedFel && hdr.compatibility && format.drmInitData == null) {
            // Сначала проверяем именно P8, даже если на устройстве нет декодера P7.
            val codecs = checkNotNull(format.codecs).replaceFirst("dvhe.07.", "dvhe.08.")
            val output = format.buildUpon().setCodecs(codecs).build()
            val compatible = if (request.failedConversion) {
                null
            } else {
                super.getDecoderInfos(selector, output, false).firstOrNull {
                    it.mimeType == MimeTypes.VIDEO_DOLBY_VISION && it.hardwareAccelerated &&
                        it.isFormatSupported(context, output)
                }
            }
            val allowed = compatible != null && converter != null
            options = HdrOptions(base, DvPath.COMPATIBLE.takeIf { allowed })
            if (!allowed || request.mode == base) return listOf(baseDecoder)
            target = output
            return listOf(checkNotNull(compatible), baseDecoder)
        }
        val dv = tested ?: defaults.firstOrNull {
            it.mimeType == MimeTypes.VIDEO_DOLBY_VISION && it.hardwareAccelerated &&
                it.isFormatSupported(context, format)
        } ?: return auto
        val original = if (xiaomi && tested != null && info.confirmedFel) DvPath.XIAOMI_FEL else DvPath.ORIGINAL
        val choices = HdrOptions(base, original)
        options = choices
        val decoder = if (choices.resolve(request.mode) == base) baseDecoder else dv
        return listOf(decoder) + auto.filterNot { it.name == decoder.name }
    }

    override fun getMediaCodecConfiguration(
        codecInfo: MediaCodecInfo,
        format: Format,
        crypto: MediaCrypto?,
        codecOperatingRate: Float
    ): MediaCodecAdapter.Configuration {
        // Не менять формат в очереди Media3. В случае запасного HEVC ему нужен оригинал.
        val output = target?.takeIf { codecInfo.mimeType == MimeTypes.VIDEO_DOLBY_VISION }
        return super.getMediaCodecConfiguration(codecInfo, output ?: format, crypto, codecOperatingRate)
    }

    override fun onQueueInputBuffer(buffer: DecoderInputBuffer) {
        if (converting) {
            val data = buffer.data
            val ok = try {
                !buffer.isEncrypted && data != null && converter?.convert(data) == true
            } catch (_: LinkageError) {
                false
            } catch (_: RuntimeException) {
                false
            }
            if (!ok) {
                throw createRendererException(
                    IllegalStateException("Ошибка преобразования Dolby Vision FEL"),
                    codecInputFormat,
                    PlaybackException.ERROR_CODE_VIDEO_FRAME_PROCESSING_FAILED
                )
            }
        }
        super.onQueueInputBuffer(buffer)
    }

    override fun onCodecInitialized(
        name: String,
        configuration: MediaCodecAdapter.Configuration,
        initializedTimestampMs: Long,
        initializationDurationMs: Long
    ) {
        super.onCodecInitialized(name, configuration, initializedTimestampMs, initializationDurationMs)
        val choices = options
        val id = applied
        converting = target != null && codecInfo?.mimeType == MimeTypes.VIDEO_DOLBY_VISION
        val stream = when (codecInfo?.mimeType) {
            MimeTypes.VIDEO_DOLBY_VISION -> {
                val path = when {
                    converting -> DvPath.COMPATIBLE
                    xiaomi && analysis?.confirmedFel == true && name == "c2.amlogic.dolby-vision.dav1.decoder" &&
                        configuration.format.codecs?.startsWith("dvhe.07.") == true -> DvPath.XIAOMI_FEL
                    else -> DvPath.ORIGINAL
                }
                HdrStream(HdrMode.DV, path)
            }
            MimeTypes.VIDEO_H265 -> when {
                name == plusDecoder -> HdrStream(HdrMode.HDR10_PLUS)
                choices != null || analysis?.hdr10 == true && analysis.dolbyVision -> HdrStream(HdrMode.HDR10)
                else -> null
            }
            else -> null
        }
        events.post { hdr.initialized(id, choices, stream, name, initializedTimestampMs) }
    }
}

@OptIn(UnstableApi::class)
private class XiaomiAudioSink(sink: AudioSink, private val provider: AudioTrackAudioOutputProvider) :
    ForwardingAudioSink(sink) {
    private val restart = Ac3Restart()
    private var ac3 = false

    override fun configure(config: AudioSink.AudioSinkConfig) {
        super.configure(config)
        ac3 = config.format.sampleMimeType == MimeTypes.AUDIO_AC3
    }

    override fun flush() {
        super.flush()
        if (ac3) restart.flush(SystemClock.elapsedRealtime())
    }

    override fun handleBuffer(buffer: ByteBuffer, presentationTimeUs: Long, encodedAccessUnitCount: Int): Boolean {
        if (ac3 && restart.pending) {
            val now = SystemClock.elapsedRealtime()
            if (restart.shouldWait(now, provider.hasPendingReleases())) return false
            Log.i("CinplexSeek", "AC3 first buffer after flush ms=${now - restart.flushedAt}")
        }
        return super.handleBuffer(buffer, presentationTimeUs, encodedAccessUnitCount)
    }
}
