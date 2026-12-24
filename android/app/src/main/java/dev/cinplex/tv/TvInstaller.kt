package dev.cinplex.tv

import android.app.PendingIntent
import android.content.BroadcastReceiver
import android.content.Context
import android.content.Intent
import android.content.pm.PackageInstaller
import android.content.pm.PackageManager
import android.os.Build
import androidx.core.content.IntentCompat
import androidx.lifecycle.Lifecycle
import java.io.File
import java.io.IOException
import kotlinx.coroutines.Dispatchers
import kotlinx.coroutines.channels.Channel
import kotlinx.coroutines.currentCoroutineContext
import kotlinx.coroutines.ensureActive
import kotlinx.coroutines.flow.first
import kotlinx.coroutines.withContext
import kotlinx.coroutines.withTimeoutOrNull

// Принимаем только результат текущего сеанса от переданного системе PendingIntent.
// Receiver закрыт для остальных приложений и сам не открывает окон из фона.
class UpdateReceiver : BroadcastReceiver() {
    override fun onReceive(context: Context, intent: Intent) {
        if (intent.getIntExtra(PackageInstaller.EXTRA_SESSION_ID, -1) == activeId) {
            results?.trySend(intent)
        }
    }

    internal companion object {
        var activeId = -1
        var results: Channel<Intent>? = null
    }
}

@Suppress("DEPRECATION")
private fun TvRelease.verify(context: Context, file: File) {
    val manager = context.packageManager
    val flags = if (Build.VERSION.SDK_INT >= 28) {
        PackageManager.GET_SIGNING_CERTIFICATES
    } else {
        PackageManager.GET_SIGNATURES
    }
    val installed = manager.getPackageInfo(context.packageName, flags)
    val apk = manager.getPackageArchiveInfo(file.absolutePath, flags) ?: throw IOException()
    val sameSigner = if (Build.VERSION.SDK_INT >= 28) {
        val expected = installed.signingInfo?.apkContentsSigners?.singleOrNull() ?: throw IOException()
        apk.signingInfo?.apkContentsSigners?.singleOrNull() == expected
    } else {
        val expected = installed.signatures?.singleOrNull() ?: throw IOException()
        apk.signatures?.singleOrNull() == expected
    }
    val versionCode = if (Build.VERSION.SDK_INT >= 28) apk.longVersionCode else apk.versionCode.toLong()
    if (!accepts(apk.packageName, apk.versionName, versionCode, sameSigner)) throw IOException()
}

private suspend fun TvRelease.write(context: Context, installer: PackageInstaller, id: Int) {
    val file = File.createTempFile("cinplex-update-", ".apk", context.cacheDir)
    try {
        fetch(file)
        verify(context, file)
        installer.openSession(id).use { session ->
            session.openWrite("base.apk", 0, size).use { output ->
                file.inputStream().use { it.copyTo(output, 64 * 1024) }
                session.fsync(output)
            }
        }
    } finally {
        file.delete()
    }
}

internal enum class InstallResult(val message: String) {
    INSTALLED("Обновление установлено."),
    CANCELLED("Установка отменена."),
    FAILED("Android не установил обновление. Попробуйте ещё раз.")
}

internal fun installResult(status: Int) = when (status) {
    PackageInstaller.STATUS_SUCCESS -> InstallResult.INSTALLED
    PackageInstaller.STATUS_FAILURE_ABORTED -> InstallResult.CANCELLED
    else -> InstallResult.FAILED
}

// Вызывается из видимого меню. При уходе в плеер композиция исчезает и отменяет работу.
internal suspend fun TvRelease.install(context: Context, lifecycle: Lifecycle, automatic: Boolean): InstallResult {
    check(UpdateReceiver.results == null)
    val installer = context.packageManager.packageInstaller
    val params = PackageInstaller.SessionParams(PackageInstaller.SessionParams.MODE_FULL_INSTALL)
    params.setAppPackageName(context.packageName)
    params.setSize(size)
    if (automatic && Build.VERSION.SDK_INT >= Build.VERSION_CODES.S) {
        params.setRequireUserAction(PackageInstaller.SessionParams.USER_ACTION_NOT_REQUIRED)
    }
    val id = installer.createSession(params)
    val results = Channel<Intent>(Channel.UNLIMITED)
    UpdateReceiver.activeId = id
    UpdateReceiver.results = results
    var success = false
    try {
        withContext(Dispatchers.IO) { write(context, installer, id) }
        currentCoroutineContext().ensureActive()
        if (lifecycle.currentState != Lifecycle.State.RESUMED || !context.packageManager.canRequestPackageInstalls()) {
            throw IOException()
        }
        val mutable = if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.S) PendingIntent.FLAG_MUTABLE else 0
        val target = Intent(context, UpdateReceiver::class.java).setPackage(context.packageName)
        val callback = PendingIntent.getBroadcast(context, id, target, PendingIntent.FLAG_UPDATE_CURRENT or mutable)
        installer.openSession(id).use { it.commit(callback.intentSender) }
        val result = withTimeoutOrNull(5 * 60_000L) {
            for (event in results) {
                val status = event.getIntExtra(PackageInstaller.EXTRA_STATUS, PackageInstaller.STATUS_FAILURE)
                if (status != PackageInstaller.STATUS_PENDING_USER_ACTION) {
                    return@withTimeoutOrNull installResult(status)
                }
                val prompt = IntentCompat.getParcelableExtra(event, Intent.EXTRA_INTENT, Intent::class.java)
                    ?: throw IOException()
                lifecycle.currentStateFlow.first { it == Lifecycle.State.RESUMED }
                context.startActivity(prompt.addFlags(Intent.FLAG_ACTIVITY_NEW_TASK))
            }
            null
        } ?: throw IOException()
        success = result == InstallResult.INSTALLED
        return result
    } finally {
        UpdateReceiver.activeId = -1
        UpdateReceiver.results = null
        results.close()
        if (!success) runCatching { installer.abandonSession(id) }
    }
}
