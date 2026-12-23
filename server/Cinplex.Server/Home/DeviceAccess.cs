using System.Buffers.Binary;
using System.Globalization;
using System.Security.Cryptography;

namespace Cinplex.Server.Home;

internal sealed record Invitation(Guid Id, DateTimeOffset Expires, string? Code);

internal sealed class DeviceAccess(HomeStore store, TimeProvider clock)
{
    private sealed record Grant(Device Device, byte[] Hash)
    {
        internal readonly CancellationTokenSource Stop = new();
    }

    private readonly Lock gate = new();
    private readonly List<Grant> grants = store.Read().Select(row => new Grant(row.Device, row.Hash)).ToList();
    private Invitation? invitation;
    private byte[]? commitment;
    private byte[]? nonce;
    private byte[]? pending;
    private byte[]? pin;

    internal Device[] Devices
    {
        get { lock (gate) return grants.Select(g => g.Device).ToArray(); }
    }

    internal Invitation? Current
    {
        get
        {
            lock (gate)
                return invitation?.Expires > clock.GetUtcNow() ? invitation : null;
        }
    }

    internal void SetServer(byte[]? serverPin)
    {
        lock (gate)
        {
            pin = serverPin;
            invitation = null;
        }
    }

    internal bool Invite()
    {
        lock (gate)
        {
            if (pin == null || Current != null)
                return false;
            invitation = new(Guid.NewGuid(), clock.GetUtcNow().AddMinutes(3), null);
            commitment = nonce = pending = null;
            return true;
        }
    }

    // Один обмен на приглашение. ТВ фиксирует ключ сервера и хеш токена
    // до случайного ответа сервера. Сам хеш раскрывает только после ответа.
    internal string? Begin(string value)
    {
        lock (gate)
        {
            if (Current == null || commitment != null || Decode(value) is not { } digest)
                return null;
            commitment = digest;
            nonce = RandomNumberGenerator.GetBytes(32);
            return Convert.ToBase64String(nonce);
        }
    }

    internal bool Finish(string value)
    {
        lock (gate)
        {
            if (Current is not { Code: null } request || commitment == null || nonce == null || pin == null ||
                Decode(value) is not { } hash || !CryptographicOperations.FixedTimeEquals(
                    commitment, SHA256.HashData([.. pin, .. hash])) ||
                grants.Any(g => CryptographicOperations.FixedTimeEquals(g.Hash, hash)))
                return false;

            pending = hash;
            var digest = SHA256.HashData([.. pin, .. nonce, .. hash]);
            var code = BinaryPrimitives.ReadUInt32BigEndian(digest) % 10_000;
            invitation = request with { Code = code.ToString("D4", CultureInfo.InvariantCulture) };
            return true;
        }
    }

    internal bool Decide(Guid id, string? name)
    {
        lock (gate)
        {
            if (Current?.Id != id)
                return false;
            if (name != null)
            {
                name = name.Trim();
                if (pending == null || name.Length is 0 or > 48 || name.Any(char.IsControl))
                    return false;
                grants.Add(new Grant(store.Add(name, pending), pending));
            }
            invitation = null;
            return true;
        }
    }

    internal bool Revoke(long id)
    {
        Grant? grant;
        lock (gate)
        {
            grant = grants.Find(g => g.Device.Id == id);
            if (grant == null)
                return false;
            store.Remove(id);
            grants.Remove(grant);
        }
        using (grant.Stop)
            grant.Stop.Cancel();
        return true;
    }

    internal CancellationTokenRegistration? Authorize(HttpContext context)
    {
        var header = context.Request.Headers.Authorization.ToString();
        if (!header.StartsWith("Bearer ", StringComparison.Ordinal) || Decode(header[7..]) is not { } token)
            return null;
        var hash = SHA256.HashData(token);
        CryptographicOperations.ZeroMemory(token);
        // Проверка и подписка неделимы относительно отзыва, в том числе для нового Range.
        lock (gate)
        {
            var grant = grants.Find(g => CryptographicOperations.FixedTimeEquals(g.Hash, hash));
            if (grant == null)
                return null;
            context.Items[typeof(Device)] = grant.Device;
            return grant.Stop.Token.Register(context.Abort);
        }
    }

    private static byte[]? Decode(string value)
    {
        var bytes = new byte[32];
        return value.Length == 44 && Convert.TryFromBase64String(value, bytes, out var size) && size == 32 &&
            Convert.ToBase64String(bytes) == value ? bytes : null;
    }
}
