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
    private val layer = analysis?.confirmedDv7
    private val converter by lazy(LazyThreadSafetyMode.NONE) { layer?.let { Dv7Converter.create(it) } }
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
        if (analysis?.dolbyVision != true && format.sampleMimeType != MimeTypes.VIDEO_DOLBY_VISION) return defaults
        val types = context.hdrTypes()
        val request = hdr.request
        val journal = hdr.journal
        journal?.dvSelection(format, types, hdr.dv7, request.mode, defaults)
        fun result(reason: String, candidates: List<MediaCodecInfo>): List<MediaCodecInfo> {
            journal?.dv("Choice", "code" to reason, "mode" to options?.base?.name, "output" to options?.dv?.name)
            candidates.forEachIndexed { index, codec ->
                journal?.dv("Order", "decoder" to codec.name, "selected" to index)
            }
            return candidates
        }
        if (requiresSecureDecoder || format.drmInitData != null) return result("protected", defaults)
        if (format.sampleMimeType != MimeTypes.VIDEO_DOLBY_VISION) return result("notDvTrack", defaults)
        val profile = when {
            format.codecs?.startsWith("dvhe.07.") == true -> 7
            format.codecs?.startsWith("dvhe.08.") == true -> 8
            else -> return result("otherProfile", defaults)
        }
        if (Display.HdrCapabilities.HDR_TYPE_DOLBY_VISION !in types) return result("noDvDisplay", defaults)
        val hardware = if (profile == 7) selector.dvHardware() else emptyList()
        val tested = if (xiaomi) hardware.firstOrNull { it.name == XIAOMI_DV7 } else null
        // Сохраняем проверенный путь Xiaomi и до завершения анализа файла.
        val auto = when {
            tested == null || layer != null -> defaults
            else -> listOf(tested) + defaults.filterNot { it.name == tested.name }
        }
        val info = analysis ?: return result("noAnalysis", auto)
        val color = format.colorInfo
        if ((info.width != null && format.width != Format.NO_VALUE && info.width != format.width) ||
            (info.height != null && format.height != Format.NO_VALUE && info.height != format.height) ||
            color?.colorRange == C.COLOR_RANGE_FULL ||
            (color != null && color.colorSpace != Format.NO_VALUE && color.colorSpace != C.COLOR_SPACE_BT2020) ||
            (color != null && color.colorTransfer != Format.NO_VALUE && color.colorTransfer != C.COLOR_TRANSFER_ST2084)
        ) {
            return result("trackMismatch", auto)
        }
        val hevc = MediaCodecUtil.getAlternativeDecoderInfosFilteredByFormatSupport(
            context,
            selector,
            format,
            false,
            false
        ).filter { it.mimeType == MimeTypes.VIDEO_H265 && it.hardwareAccelerated }
        if (hevc.isEmpty()) return result("noHevcBase", auto)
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
        ) ?: return result("baseMismatch", auto)
        plusDecoder = plus?.name
        val baseDecoder = plus ?: hevc.first()
        if (layer != null && request.forceBase) {
            options = HdrOptions(base, null)
            return result("videoError", listOf(baseDecoder))
        }
        if (layer != null && hdr.dv7.convert(layer)) {
            // Сначала проверяем именно P8, даже если на устройстве нет декодера P7.
            val codecs = checkNotNull(format.codecs).replaceFirst("dvhe.07.", "dvhe.08.")
            val output = format.buildUpon().setCodecs(codecs).build()
            val compatible = super.getDecoderInfos(selector, output, false).filter {
                it.mimeType == MimeTypes.VIDEO_DOLBY_VISION && it.hardwareAccelerated &&
                    it.isFormatSupported(context, output)
            }
            val allowed = compatible.isNotEmpty() && converter != null
            options = HdrOptions(base, DvPath.COMPATIBLE.takeIf { allowed })
            if (request.mode == base) return result("manualBase", listOf(baseDecoder))
            if (compatible.isEmpty()) return result("noP8Decoder", listOf(baseDecoder))
            if (!allowed) return result("noFilter", listOf(baseDecoder))
            target = output
            return result("convert81", compatible + baseDecoder)
        }
        if (layer != null) {
            // Media3 #3486. Только для подтверждённого оригинала P7 разрешаем
            // аппаратные декодеры, которые не указывают этот профиль в Android.
            val supported = defaults.filter {
                it.mimeType == MimeTypes.VIDEO_DOLBY_VISION && it.isFormatSupported(context, format)
            }.mapTo(mutableSetOf()) { it.name }
            val names = dv7Order(hardware.dvChoices(), xiaomi, hdr.dv7.preferred, supported)
            val codecs = names.mapNotNull(hardware.associateBy { it.name }::get)
            val path = when {
                codecs.isEmpty() -> null
                xiaomi && layer == Dv7Layer.FEL && codecs.first() == tested -> DvPath.XIAOMI_FEL
                else -> DvPath.ORIGINAL
            }
            options = HdrOptions(base, path)
            if (request.mode == base) return result("manualBase", listOf(baseDecoder))
            if (codecs.isEmpty()) return result("noDv7Candidate", listOf(baseDecoder))
            return result("original7", codecs + baseDecoder)
        }
        val dv = tested ?: defaults.firstOrNull {
            it.mimeType == MimeTypes.VIDEO_DOLBY_VISION && it.hardwareAccelerated &&
                it.isFormatSupported(context, format)
        } ?: return result("noSupportedDecoder", auto)
        val choices = HdrOptions(base)
        options = choices
        val decoder = if (choices.resolve(request.mode) == base) baseDecoder else dv
        return result("standard", listOf(decoder) + auto.filterNot { it.name == decoder.name })
    }

    override fun getMediaCodecConfiguration(
        codecInfo: MediaCodecInfo,
        format: Format,
        crypto: MediaCrypto?,
        codecOperatingRate: Float
    ): MediaCodecAdapter.Configuration {
        // Не менять формат в очереди Media3. В случае запасного HEVC ему нужен оригинал.
        val output = target?.takeIf { codecInfo.mimeType == MimeTypes.VIDEO_DOLBY_VISION }
        if (analysis?.dolbyVision == true) {
            val profile = when {
                output != null -> 8
                codecInfo.mimeType == MimeTypes.VIDEO_DOLBY_VISION -> analysis.dvProfile
                else -> null
            }
            hdr.journal?.dv("Attempt", "decoder" to codecInfo.name, "dv" to profile)
        }
        return super.getMediaCodecConfiguration(codecInfo, output ?: format, crypto, codecOperatingRate)
    }

    override fun onCodecError(codecError: Exception) {
        if (analysis?.dolbyVision == true) {
            val init = codecError as? DecoderInitializationException
            hdr.journal?.dv(
                if (init != null) "InitError" else "CodecError",
                "decoder" to (init?.codecInfo ?: codecInfo)?.name,
                "code" to (codecError.cause ?: codecError).javaClass.simpleName
            )
        }
        super.onCodecError(codecError)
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
                    IllegalStateException("Ошибка преобразования Dolby Vision 7"),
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
        val id = applied
        converting = target != null && codecInfo?.mimeType == MimeTypes.VIDEO_DOLBY_VISION
        val stream = when (codecInfo?.mimeType) {
            MimeTypes.VIDEO_DOLBY_VISION -> {
                val path = when {
                    converting -> DvPath.COMPATIBLE
                    xiaomi && layer == Dv7Layer.FEL && name == XIAOMI_DV7 &&
                        configuration.format.codecs?.startsWith("dvhe.07.") == true -> DvPath.XIAOMI_FEL
                    else -> DvPath.ORIGINAL
                }
                HdrStream(HdrMode.DV, path)
            }
            MimeTypes.VIDEO_H265 -> when {
                name == plusDecoder -> HdrStream(HdrMode.HDR10_PLUS)
                options != null || analysis?.hdr10 == true && analysis.dolbyVision -> HdrStream(HdrMode.HDR10)
                else -> null
            }
            else -> null
        }
        val choices = if (stream?.dv != null) options?.copy(dv = stream.dv) else options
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
