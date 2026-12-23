package dev.cinplex.tv

import android.content.Context
import android.security.keystore.KeyGenParameterSpec
import android.security.keystore.KeyProperties
import android.util.AtomicFile
import java.io.File
import java.io.IOException
import java.security.KeyStore
import javax.crypto.Cipher
import javax.crypto.KeyGenerator
import javax.crypto.SecretKey
import javax.crypto.spec.GCMParameterSpec

internal class DeviceVault(context: Context) {
    private val file = AtomicFile(File(context.noBackupFilesDir, "home-v1"))
    private val alias = "cinplex.home.v1"
    private val store by lazy { KeyStore.getInstance("AndroidKeyStore").apply { load(null) } }

    fun read(): Credentials? {
        if (!file.baseFile.exists()) return null
        val key = store.getKey(alias, null) as? SecretKey ?: throw IOException()
        val data = file.readFully()
        if (data.size < 12 + 64 + 16) throw IOException()
        val cipher = Cipher.getInstance("AES/GCM/NoPadding")
        cipher.init(Cipher.DECRYPT_MODE, key, GCMParameterSpec(128, data, 0, 12))
        val plain = cipher.doFinal(data, 12, data.size - 12)
        try {
            return Credentials(
                homeOrigin(plain.decodeToString(64)),
                plain.copyOfRange(0, 32),
                plain.copyOfRange(32, 64)
            )
        } finally {
            plain.fill(0)
        }
    }

    fun save(credentials: Credentials) {
        val key = store.getKey(alias, null) as? SecretKey ?: run {
            val generator = KeyGenerator.getInstance(KeyProperties.KEY_ALGORITHM_AES, "AndroidKeyStore")
            generator.init(
                KeyGenParameterSpec.Builder(alias, KeyProperties.PURPOSE_ENCRYPT or KeyProperties.PURPOSE_DECRYPT)
                    .setKeySize(256)
                    .setBlockModes(KeyProperties.BLOCK_MODE_GCM)
                    .setEncryptionPaddings(KeyProperties.ENCRYPTION_PADDING_NONE)
                    .build()
            )
            generator.generateKey()
        }
        val cipher = Cipher.getInstance("AES/GCM/NoPadding")
        cipher.init(Cipher.ENCRYPT_MODE, key)
        check(cipher.iv.size == 12)
        val data = credentials.pin + credentials.token + credentials.origin.toString().encodeToByteArray()
        val sealed = try {
            cipher.doFinal(data)
        } finally {
            data.fill(0)
        }
        val output = file.startWrite()
        try {
            output.write(cipher.iv)
            output.write(sealed)
            file.finishWrite(output)
        } catch (e: Exception) {
            file.failWrite(output)
            throw e
        }
    }

    fun forget() {
        file.delete()
        store.deleteEntry(alias)
    }
}
