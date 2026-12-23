package dev.cinplex.tv

import org.junit.Assert.assertEquals
import org.junit.Assert.assertFalse
import org.junit.Assert.assertNull
import org.junit.Assert.assertThrows
import org.junit.Assert.assertTrue
import org.junit.Test

class TvReleaseTest {
    private val hash = "ab".repeat(32)
    private fun release(version: String = "1.10.0") = """
        {"draft":false,"prerelease":false,"tag_name":"v$version","assets":[
          {"name":"Cinplex-Server-$version-win-x64.exe"},
          {"name":"Cinplex-TV-$version.apk","size":1000,"digest":"sha256:$hash",
           "browser_download_url":"https://other.invalid/app.apk"}]}
    """.trimIndent()

    @Test
    fun firstDayAndDelayAcrossRestarts() {
        val first = UPDATE_DAY * 10
        assertFalse(updateDue(first, 0, first + UPDATE_DAY - 1))
        assertTrue(updateDue(first, 0, first + UPDATE_DAY))
        val checked = first + UPDATE_DAY
        assertFalse(updateDue(first, checked, first))
        assertFalse(updateDue(first, checked, checked + UPDATE_DAY - 1))
        assertTrue(updateDue(first, checked, checked + UPDATE_DAY))
    }

    @Test
    fun versionIsNumericAndAssetLocationIsFixed() {
        val newer = checkNotNull(TvRelease.parse(release(), "1.9.9"))
        assertEquals("https://github.com/ZerEl21/cinplex/releases/download/v1.10.0/Cinplex-TV-1.10.0.apk", newer.url)
        assertEquals(hash, newer.sha256)
        assertNull(TvRelease.parse(release(), "1.10.0"))
        assertNull(TvRelease.parse(release(), "1.11.0"))
        assertNull(TvRelease.parse(release(), "2.0.0"))
    }

    @Test
    fun malformedOrIncompleteReleaseIsRejected() {
        for (invalid in listOf(
            release("../2.1.0"), release("1.11.0-beta"), release("1.01.3"),
            release().replace("draft\":false", "draft\":true"),
            release().replace("prerelease\":false", "prerelease\":true"),
            release().replace("1000", "0"), release().replace("1000", (APK_LIMIT + 1).toString()),
            release().replace(".apk", ".exe"), release().replace(hash, "abc")
        )) {
            assertThrows(RuntimeException::class.java) { TvRelease.parse(invalid, "1.0.0") }
        }
    }

    @Test
    fun requireOurPackageSignerVersionAndIncreasingCode() {
        val update = checkNotNull(TvRelease.parse(release(), "1.0.0"))
        val id = BuildConfig.APPLICATION_ID
        val code = BuildConfig.VERSION_CODE + 1L
        assertTrue(update.accepts(id, update.version, code, true))
        assertFalse(update.accepts(id, update.version, code, false))
        assertFalse(update.accepts("other", update.version, code, true))
        assertFalse(update.accepts(id, null, code, true))
        assertFalse(update.accepts(id, "1.11.1", code, true))
        assertFalse(update.accepts(id, update.version, code - 1, true))
    }
}
