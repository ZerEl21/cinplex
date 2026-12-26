package dev.cinplex.tv

import android.media.MediaCodecInfo.CodecProfileLevel
import org.junit.Assert.assertEquals
import org.junit.Assert.assertFalse
import org.junit.Assert.assertNull
import org.junit.Assert.assertTrue
import org.junit.Test

class Dv7Test {
    private val native = DvDecoder("native", setOf(CodecProfileLevel.DolbyVisionProfileDvheDtb))
    private val hevc = DvDecoder("hevc", setOf(CodecProfileLevel.DolbyVisionProfileDvheSt))
    private val p5 = DvDecoder("p5", setOf(CodecProfileLevel.DolbyVisionProfileDvheStn))
    private val other = DvDecoder("other", setOf(CodecProfileLevel.DolbyVisionProfileDvavSe))
    private val unknown = DvDecoder("unknown", emptySet())
    private val xiaomi = other.copy(name = XIAOMI_DV7)

    @Test
    fun conversionAppliesOnlyToTheSelectedLayer() {
        val settings = Dv7Settings()
        assertTrue(settings.convert(Dv7Layer.FEL))
        assertFalse(settings.convert(Dv7Layer.MEL))
        assertNull(settings.preferred)
        for (fel in listOf(true, false)) {
            for (mel in listOf(true, false)) {
                val selection = Dv7Settings(fel, mel, "preferred")
                assertEquals(fel, selection.convert(Dv7Layer.FEL))
                assertEquals(mel, selection.convert(Dv7Layer.MEL))
            }
        }
    }

    @Test
    fun prioritizeTestedAndSupportedRoutesThenHevcBeforeProfileFive() {
        val decoders = listOf(other, p5, unknown, xiaomi, hevc, native, native)
        assertEquals(listOf("native", "hevc", "unknown", "p5"), dv7Order(decoders, false))
        assertEquals(listOf(XIAOMI_DV7, "native", "hevc", "unknown", "p5"), dv7Order(decoders, true))
        assertEquals(listOf("hevc", "unknown", "p5"), dv7Order(listOf(p5, unknown, hevc), false))
        assertEquals(listOf("unknown", "hevc"), dv7Order(listOf(hevc, unknown), false, supported = setOf("unknown")))
        assertTrue(dv7Order(listOf(other), false, "other").isEmpty())
    }

    @Test
    fun originalMelTriesProfileEightBeforeXiaomiOrNativeUnlessOverridden() {
        assertTrue(DvDecoder("p8", setOf(256)).profile8)
        assertFalse(DvDecoder("p7", setOf(128)).profile8)
        val both = native.copy(name = "both", profiles = native.profiles + hevc.profiles)
        val codecs = listOf(p5, native, xiaomi, hevc, both, hevc)
        fun order(preferred: String? = null, layer: Dv7Layer = Dv7Layer.MEL) =
            dv7Order(codecs, true, preferred, setOf("native", "both"), layer)
        val mel = listOf("both", "hevc", XIAOMI_DV7, "native", "p5")
        assertEquals(mel, order())
        assertEquals(mel, order("removed"))
        assertEquals(listOf("p5") + mel.dropLast(1), order("p5"))
        assertEquals(listOf(XIAOMI_DV7, "native", "both", "hevc", "p5"), order(layer = Dv7Layer.FEL))
        assertEquals(
            listOf(XIAOMI_DV7, "native", "p5"),
            dv7Order(listOf(native, p5, xiaomi), true, layer = Dv7Layer.MEL)
        )
    }

    @Test
    fun preferenceMovesOneDecoderAndPreservesFallbacksWithoutDuplicates() {
        val decoders = listOf(xiaomi, hevc, native, hevc.copy(name = "second"))
        val normal = listOf(XIAOMI_DV7, "native", "hevc", "second")
        for (preferred in normal) {
            assertEquals(listOf(preferred) + (normal - preferred), dv7Order(decoders, true, preferred))
        }
        assertEquals(normal, dv7Order(decoders, true, "removed"))
        assertEquals(SettingsPage.DV7, SettingsPage.DECODER.parent)
        assertEquals(2, SettingsPage.DECODER.row)
        assertEquals(2, SettingsPage.DV7.row)
    }
}
