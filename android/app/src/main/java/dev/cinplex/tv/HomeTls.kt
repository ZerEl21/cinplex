package dev.cinplex.tv

import java.io.IOException
import java.net.InetSocketAddress
import java.net.URI
import java.security.GeneralSecurityException
import java.security.MessageDigest
import java.security.cert.CertificateException
import java.security.cert.X509Certificate
import java.util.Base64
import javax.net.ssl.SSLContext
import javax.net.ssl.SSLException
import javax.net.ssl.SSLSocket
import javax.net.ssl.X509TrustManager

internal fun homeOrigin(input: String): URI {
    val text = input.trim().removePrefix("https://")
    val host = text.substringBefore(':')
    val parts = host.split('.').map { it.toIntOrNull() }
    require(parts.size == 4 && parts.all { it != null && it in 0..255 } && parts.joinToString(".") == host)
    require(
        parts[0] == 10 || parts[0] == 172 && parts[1] in 16..31 ||
            parts[0] == 192 && parts[1] == 168 || host == "127.0.0.1"
    )
    val port = text.substringAfter(':', "38401")
    require(port.toIntOrNull() in 1..65535 && port == port.toInt().toString())
    return URI("https://$host:$port")
}

internal fun sha256(vararg values: ByteArray): ByteArray =
    MessageDigest.getInstance("SHA-256").apply { values.forEach { update(it) } }.digest()

internal fun ByteArray.base64(): String = Base64.getEncoder().encodeToString(this)

// Собственная точка доверия только для соединений Cinplex. Имя узла
// проверяется и здесь по IP SAN, и штатным механизмом HttpsURLConnection.
internal class HomeTls(private val host: String, private val pin: ByteArray?) : X509TrustManager {
    private var candidate: ByteArray? = null

    fun sockets() = SSLContext.getInstance("TLS").apply {
        init(null, arrayOf(this@HomeTls), null)
    }.socketFactory

    override fun getAcceptedIssuers(): Array<X509Certificate> = emptyArray()

    override fun checkClientTrusted(chain: Array<X509Certificate>, authType: String): Unit =
        throw CertificateException()

    override fun checkServerTrusted(chain: Array<X509Certificate>, authType: String) {
        val cert = chain.singleOrNull() ?: throw CertificateException()
        if (cert.basicConstraints != -1 || cert.issuerX500Principal != cert.subjectX500Principal ||
            cert.sigAlgOID != "1.2.840.10045.4.3.2" || cert.keyUsage?.firstOrNull() != true ||
            cert.extendedKeyUsage?.contains("1.3.6.1.5.5.7.3.1") != true ||
            cert.subjectAlternativeNames?.any { it[0] == 7 && it[1] == host } != true
        ) {
            throw CertificateException()
        }
        cert.checkValidity()
        try {
            cert.verify(cert.publicKey)
        } catch (_: GeneralSecurityException) {
            throw CertificateException()
        }
        val actual = sha256(cert.publicKey.encoded)
        if (pin == null) {
            candidate = actual
            throw CertificateException()
        }
        if (!MessageDigest.isEqual(pin, actual)) throw CertificateException()
    }

    companion object {
        // При первом чтении сертификата намеренно прерываем рукопожатие.
        // По этому сокету нельзя отправить ни запрос, ни учётные данные.
        fun discover(origin: URI): ByteArray {
            val probe = HomeTls(origin.host, null)
            (probe.sockets().createSocket() as SSLSocket).use { socket ->
                socket.soTimeout = 8000
                socket.connect(InetSocketAddress(origin.host, origin.port), 5000)
                try {
                    socket.startHandshake()
                } catch (e: SSLException) {
                    return probe.candidate ?: throw e
                }
                throw IOException()
            }
        }
    }
}
