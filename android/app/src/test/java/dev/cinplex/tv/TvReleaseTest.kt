package dev.cinplex.tv

import android.content.pm.PackageInstaller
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
    fun cancelledInstallationIsNotADownloadError() {
        val cancelled = installResult(PackageInstaller.STATUS_FAILURE_ABORTED)
        assertEquals(InstallResult.CANCELLED, cancelled)
        assertEquals("Установка отменена.", cancelled.message)
        assertEquals(InstallResult.INSTALLED, installResult(PackageInstaller.STATUS_SUCCESS))
        assertEquals(InstallResult.FAILED, installResult(PackageInstaller.STATUS_FAILURE_BLOCKED))
        assertEquals(InstallResult.FAILED, installResult(PackageInstaller.STATUS_FAILURE_INVALID))
    }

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
    fun serverOnlyReleaseKeepsApkVersionUnderNewTag() {
        val json = release("1.11.0").replace("TV-1.11.0", "TV-1.10.0")
        assertNull(TvRelease.parse(json, "1.10.0"))
        assertNull(TvRelease.parse(json, "1.10.1"))
        val update = checkNotNull(TvRelease.parse(json, "1.9.9"))
        assertEquals("1.10.0", update.version)
        assertEquals("https://github.com/ZerEl21/cinplex/releases/download/v1.11.0/Cinplex-TV-1.10.0.apk", update.url)
        assertTrue(update.accepts(BuildConfig.APPLICATION_ID, "1.10.0", BuildConfig.VERSION_CODE + 1L, true))
        assertFalse(update.accepts(BuildConfig.APPLICATION_ID, "1.11.0", BuildConfig.VERSION_CODE + 1L, true))
    }

    @Test
    fun ambiguousOrInvalidApkIsRejected() {
        for (invalid in listOf("1.10.1", "1.09.0", "1.9.1-beta", "../1.9.1", "")) {
            assertThrows(RuntimeException::class.java) {
                TvRelease.parse(release().replace("TV-1.10.0", "TV-$invalid"), "1.0.0")
            }
        }
        for (extra in listOf("1.10.0", "1.9.0")) {
            val json = release().replace("Cinplex-Server-1.10.0-win-x64.exe", "Cinplex-TV-$extra.apk")
            assertThrows(RuntimeException::class.java) { TvRelease.parse(json, "1.0.0") }
        }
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
