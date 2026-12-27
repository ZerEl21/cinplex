package dev.cinplex.tv

import android.net.Uri
import androidx.annotation.OptIn
import androidx.media3.common.C
import androidx.media3.common.util.UnstableApi
import androidx.media3.datasource.BaseDataSource
import androidx.media3.datasource.DataSpec
import java.io.DataInputStream
import java.io.EOFException
import java.io.IOException

@OptIn(UnstableApi::class)
internal class VideoDataSource(
    private val home: HomeTransport,
    private val video: Video,
    private val speed: ReadSpeed,
    private val block: ReadBlock,
    private val trace: () -> SeekTrace?
) : BaseDataSource(true) {
    private var stream: MediaStream? = null
    private var currentUri: Uri? = null
    private var remaining = 0L
    private var m2ts: Boolean? = null
    private var packets: M2ts? = null
    private var input: DataInputStream? = null
    private var firstRead: SeekTrace? = null
    private var openedAt = 0L

    override fun getUri(): Uri? = currentUri

    // В фабрику демультиплексора передаём только признак поддержки CPI
    // при подтверждённом шаге 192. Заголовки соединения ей не нужны.
    override fun getResponseHeaders(): Map<String, List<String>> = if (m2ts == true && stream?.hasClipIndex == true) {
        mapOf(ClipIndex.HEADER to listOf(ClipIndex.VERSION))
    } else {
        emptyMap()
    }

    override fun open(dataSpec: DataSpec): Long {
        if (dataSpec.uri.toString() != video.uri || dataSpec.httpMethod != DataSpec.HTTP_METHOD_GET) throw IOException()
        transferInitializing(dataSpec)
        val length = dataSpec.length.takeUnless { it == C.LENGTH_UNSET.toLong() }
        if (m2ts == null) {
            m2ts = video.transportStream &&
                home.open(video, 0, M2ts.PROBE_BYTES.toLong()).use { M2ts.matches(it.input.readBytes()) }
        }
        val adapter = if (m2ts == true) M2ts(dataSpec.position, length) else null
        val start = adapter?.start ?: dataSpec.position
        val size = adapter?.size ?: length
        firstRead = trace()?.also { it.log("open start=$start size=${size ?: -1}") }
        openedAt = System.nanoTime()
        val opened = home.open(video, start, size)
        firstRead?.log("headers bytes=${opened.length}")
        remaining = try {
            adapter?.available(opened.length) ?: opened.length
        } catch (error: IOException) {
            opened.close()
            throw error
        }
        stream = opened
        currentUri = dataSpec.uri
        packets = adapter
        input = DataInputStream(block.stream(opened.input, home.journal))
        transferStarted(dataSpec)
        return remaining
    }

    override fun read(buffer: ByteArray, offset: Int, length: Int): Int {
        if (length == 0) return 0
        if (remaining == 0L) return C.RESULT_END_OF_INPUT
        val data = checkNotNull(input)
        val count = minOf(length.toLong(), remaining).toInt()
        val size = packets?.read(data, buffer, offset, count) ?: data.read(buffer, offset, count)
        if (size == -1) throw EOFException()
        if (openedAt != 0L) {
            home.journal.event(
                "firstRead",
                "request" to stream?.id,
                "elapsedMs" to (System.nanoTime() - openedAt) / 1_000_000
            )
            openedAt = 0
        }
        firstRead?.let {
            it.log("firstRead bytes=$size")
            firstRead = null
        }
        remaining -= size
        speed.received(size)
        home.journal.consumed.addAndGet(size.toLong())
        bytesTransferred(size)
        return size
    }

    override fun close() {
        val opened = stream ?: return
        home.journal.event("close", "request" to opened.id)
        stream = null
        firstRead = null
        input = null
        packets = null
        currentUri = null
        try {
            opened.close()
        } finally {
            transferEnded()
        }
    }
}
