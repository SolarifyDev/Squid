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

    private const int JwtKeyMinimumBytes = 256 / 8;

    private readonly Lazy<byte[]> _key = new(() => DeriveKey(jwtKey?.Value));

    public string Of(object message)
    {
        var payload = Encoding.UTF8.GetBytes(message.GetType().FullName + "\n" + IdempotencyJson.SerializeRequest(message));

        return Convert.ToHexString(HMACSHA256.HashData(_key.Value, payload)).ToLowerInvariant();
    }

    // The JWT key is padded the way UserTokenService pads it before signing.
    public static byte[] DeriveKey(string jwtKey)
    {
        if (string.IsNullOrEmpty(jwtKey))
            throw new InvalidOperationException("Authentication:Jwt:SymmetricKey is not configured");

        var ikm = Encoding.UTF8.GetBytes(jwtKey.PadRight(JwtKeyMinimumBytes, '\0'));

        return HKDF.DeriveKey(HashAlgorithmName.SHA256, ikm, 32, salt: null, info: Encoding.UTF8.GetBytes(KeyInfo));
    }
}
