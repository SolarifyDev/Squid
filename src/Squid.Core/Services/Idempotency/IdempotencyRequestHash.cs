using System.Security.Cryptography;
using System.Text;
using Squid.Core.Settings.Authentication;

namespace Squid.Core.Services.Idempotency;

/// <summary>
/// The request hash stored with a key: HMAC-SHA256 over the message type and its <see cref="IdempotencyJson.RequestOptions"/> JSON. A keyed hash
/// because the JSON may hold a secret (a password, a token) and a plain SHA-256 of a low-entropy secret can be guessed offline from the table.
/// The key is derived from the JWT signing key (always configured, shared by every replica) with HKDF under its own <see cref="KeyInfo"/>, so
/// it is never the JWT key itself.
/// </summary>
public sealed class IdempotencyRequestHash(JwtSymmetricKeySetting jwtKey) : ISingletonDependency
{
    public const string KeyInfo = "squid:idempotency-request-hash:v1";

    private readonly Lazy<byte[]> _key = new(() => DeriveKey(jwtKey?.Value));

    public string Of(object message)
    {
        var payload = Encoding.UTF8.GetBytes(message.GetType().FullName + "\n" + IdempotencyJson.SerializeRequest(message));

        return Convert.ToHexString(HMACSHA256.HashData(_key.Value, payload)).ToLowerInvariant();
    }

    public static byte[] DeriveKey(string jwtKey) => JwtDerivedKey.Derive(jwtKey, KeyInfo);
}
