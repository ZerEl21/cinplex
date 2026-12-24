using System.Net;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using Cinplex.Server.Sources;

namespace Cinplex.Server.Home;

internal sealed record Device(long Id, string Name, DateTime Approved);

internal sealed class HomeStore(FolderStore folders)
{
    internal (bool Enabled, Guid Adapter, bool FirewallRequested) Settings()
    {
        using var db = folders.Open();
        using var command = db.CreateCommand();
        command.CommandText = "SELECT enabled, adapter, firewall_requested FROM home_settings WHERE id = 1";
        using var reader = command.ExecuteReader();
        if (!reader.Read())
            return (!folders.Development, Guid.Empty, false);
        return (reader.GetBoolean(0), Guid.TryParse(reader.GetString(1), out var adapter) ? adapter : Guid.Empty,
            reader.GetBoolean(2));
    }

    internal void RememberSettings(bool enabled, Guid adapter, bool firewallRequested)
    {
        using var db = folders.Open();
        using var command = db.CreateCommand();
        command.CommandText = """
            INSERT OR REPLACE INTO home_settings(id, enabled, adapter, firewall_requested)
            VALUES(1, $enabled, $adapter, $requested)
            """;
        command.Parameters.AddWithValue("$enabled", enabled);
        command.Parameters.AddWithValue("$adapter", adapter.ToString());
        command.Parameters.AddWithValue("$requested", firewallRequested);
        command.ExecuteNonQuery();
    }

    internal int FallbackPort()
    {
        using var db = folders.Open();
        using var command = db.CreateCommand();
        command.CommandText = "SELECT port FROM home_fallback WHERE id = 1";
        return command.ExecuteScalar() is long port and >= 1024 and <= 65535 ? (int)port : 0;
    }

    internal void RememberFallback(int port)
    {
        using var db = folders.Open();
        using var command = db.CreateCommand();
        command.CommandText = "INSERT OR REPLACE INTO home_fallback(id, port) VALUES(1, $port)";
        command.Parameters.AddWithValue("$port", port);
        command.ExecuteNonQuery();
    }

    internal X509Certificate2 Certificate(IPAddress address)
    {
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        using var db = folders.Open();
        using var command = db.CreateCommand();
        command.CommandText = "SELECT protected_key FROM home_identity WHERE id = 1";
        if (command.ExecuteScalar() is byte[] saved)
        {
            // При ошибке DPAPI нельзя молча заменить известный телевизорам ключ.
            var bytes = ProtectedData.Unprotect(saved, null, DataProtectionScope.CurrentUser);
            try { key.ImportPkcs8PrivateKey(bytes, out _); }
            finally { CryptographicOperations.ZeroMemory(bytes); }
        }
        else
        {
            var bytes = key.ExportPkcs8PrivateKey();
            try
            {
                command.CommandText = "INSERT INTO home_identity VALUES(1, $key)";
                command.Parameters.AddWithValue("$key",
                    ProtectedData.Protect(bytes, null, DataProtectionScope.CurrentUser));
                command.ExecuteNonQuery();
            }
            finally { CryptographicOperations.ZeroMemory(bytes); }
        }

        var request = new CertificateRequest("CN=Cinplex", key, HashAlgorithmName.SHA256);
        var names = new SubjectAlternativeNameBuilder();
        names.AddIpAddress(address);
        request.CertificateExtensions.Add(names.Build());
        request.CertificateExtensions.Add(new X509BasicConstraintsExtension(false, false, 0, true));
        request.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.DigitalSignature, true));
        request.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension(new OidCollection
        {
            new Oid("1.3.6.1.5.5.7.3.1")
        }, true));
        var now = DateTimeOffset.UtcNow;
        using var issued = request.CreateSelfSigned(now.AddMinutes(-5), now.AddYears(1));
        // Schannel на Windows 10 нужен контейнер ключа. Импорт в профиль
        // без PersistKeySet и Exportable, освободить после остановки Kestrel.
        var pfx = issued.Export(X509ContentType.Pkcs12);
        try { return X509CertificateLoader.LoadPkcs12(pfx, null, X509KeyStorageFlags.UserKeySet); }
        finally { CryptographicOperations.ZeroMemory(pfx); }
    }

    internal IEnumerable<(Device Device, byte[] Hash)> Read()
    {
        using var db = folders.Open();
        using var command = db.CreateCommand();
        command.CommandText = "SELECT id, name, approved_utc, token_hash FROM home_devices ORDER BY id";
        using var rows = command.ExecuteReader();
        while (rows.Read())
            yield return (new Device(rows.GetInt64(0), rows.GetString(1),
                new DateTime(rows.GetInt64(2), DateTimeKind.Utc)), (byte[])rows[3]);
    }

    internal Device Add(string name, byte[] hash)
    {
        using var db = folders.Open();
        using var command = db.CreateCommand();
        command.CommandText = """
            INSERT INTO home_devices(name, approved_utc, token_hash)
            VALUES($name, $now, $hash) RETURNING id
            """;
        var now = DateTime.UtcNow;
        command.Parameters.AddWithValue("$name", name);
        command.Parameters.AddWithValue("$now", now.Ticks);
        command.Parameters.AddWithValue("$hash", hash);
        return new Device((long)command.ExecuteScalar()!, name, now);
    }

    internal void Remove(long id)
    {
        using var db = folders.Open();
        using var command = db.CreateCommand();
        command.CommandText = "DELETE FROM home_devices WHERE id = $id";
        command.Parameters.AddWithValue("$id", id);
        command.ExecuteNonQuery();
    }
}
