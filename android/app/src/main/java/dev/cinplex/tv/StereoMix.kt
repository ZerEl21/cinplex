package dev.cinplex.tv

import android.media.AudioFormat
import androidx.annotation.OptIn
import androidx.media3.common.audio.ChannelMixingMatrix
import androidx.media3.common.util.UnstableApi

// Срабатывает только для многоканального PCM, оставшегося после системного декодера.
// В кадре PCM позиции идут по возрастанию битов маски Android.
@OptIn(UnstableApi::class)
internal fun stereoMatrix(count: Int, mask: Int): ChannelMixingMatrix {
    if (count <= 2) return ChannelMixingMatrix.createForConstantGain(count, count)
    val weights = FloatArray(count * 2)
    var positions = mask
    var left = 0f
    var right = 0f
    for (i in 0 until count) {
        val speaker = positions.takeLowestOneBit()
        positions = positions xor speaker
        val l = 2 * i
        val r = l + 1
        when (speaker) {
            AudioFormat.CHANNEL_OUT_FRONT_LEFT -> weights[l] = 1f
            AudioFormat.CHANNEL_OUT_FRONT_RIGHT -> weights[r] = 1f
            AudioFormat.CHANNEL_OUT_BACK_LEFT, AudioFormat.CHANNEL_OUT_SIDE_LEFT,
            AudioFormat.CHANNEL_OUT_FRONT_LEFT_OF_CENTER, AudioFormat.CHANNEL_OUT_TOP_FRONT_LEFT,
            AudioFormat.CHANNEL_OUT_TOP_BACK_LEFT, AudioFormat.CHANNEL_OUT_TOP_SIDE_LEFT -> weights[l] = .7071f
            AudioFormat.CHANNEL_OUT_BACK_RIGHT, AudioFormat.CHANNEL_OUT_SIDE_RIGHT,
            AudioFormat.CHANNEL_OUT_FRONT_RIGHT_OF_CENTER, AudioFormat.CHANNEL_OUT_TOP_FRONT_RIGHT,
            AudioFormat.CHANNEL_OUT_TOP_BACK_RIGHT, AudioFormat.CHANNEL_OUT_TOP_SIDE_RIGHT -> weights[r] = .7071f
            AudioFormat.CHANNEL_OUT_LOW_FREQUENCY, AudioFormat.CHANNEL_OUT_LOW_FREQUENCY_2 -> Unit
            else -> {
                // Центр с речью подмешиваем поровну. При неизвестной позиции сохраняем звук с обеих сторон.
                weights[l] = if (speaker == AudioFormat.CHANNEL_OUT_FRONT_CENTER) .7071f else .5f
                weights[r] = weights[l]
            }
        }
        left += weights[l]
        right += weights[r]
    }
    // Общий запас для одновременных пиков сохраняет баланс между левой и правой сторонами.
    return ChannelMixingMatrix(count, 2, weights).scaleBy(1f / maxOf(1f, left, right))
}
