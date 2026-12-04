using System.Security.Cryptography;
using System.Text;
using Squid.Message.Enums.Account;

namespace Squid.Core.Services.Account.ApiKeys;

/// <summary>Generates API keys and derives what is stored about them: the hash authentication looks up, the hint people see, and the legacy column value.</summary>
public static class ApiKeyMaterial
{
    public const string Prefix = "API-";
    public const string Alphabet = "ABCDEFGHIJKLMNOPQRSTUVWXYZ0123456789";
    public const int RandomLength = 32;
    public const int HintLength = 8;
    public const int LegacyHintLength = 4;

    private const string HashedPlaceholderPrefix = "sha256\n";

    /// <summary><c>API-</c> plus 32 characters of <c>[A-Z0-9]</c>, drawn uniformly from a CSPRNG (no modulo bias).</summary>
    public static string Generate() => Prefix + RandomNumberGenerator.GetString(Alphabet, RandomLength);

    public static string Hash(string rawKey) => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(rawKey)));

    /// <summary>The first 8 characters of a key in the current format (<c>API-XXXX</c>), the first 4 of an older one — the same rule the migration applied.</summary>
    public static string Hint(string rawKey) => rawKey[..Math.Min(IsCurrentFormat(rawKey) ? HintLength : LegacyHintLength, rawKey.Length)];

    /// <summary>
    /// What goes in the legacy plaintext column. Bootstrap keys keep their raw value: install scripts embed it and older replicas look it up.
    /// User keys get a placeholder holding a line break, which no HTTP header value can carry, so an older replica's plaintext lookup never matches it.
    /// Removing the plaintext of bootstrap and pre-hash rows is a later step, once no replica runs the plaintext lookup.
    /// </summary>
    public static string StoredValue(string rawKey, string keyHash, ApiKeyKind kind) => kind == ApiKeyKind.Bootstrap ? rawKey : HashedPlaceholderPrefix + keyHash;

    public static bool IsHashedPlaceholder(string storedValue) => storedValue != null && storedValue.StartsWith(HashedPlaceholderPrefix, StringComparison.Ordinal);

    /// <summary><c>API-</c> plus 32 characters. Also tells an API key sent as a bearer token apart from a JWT, which never starts with <c>API-</c>.</summary>
    public static bool IsCurrentFormat(string rawKey) => rawKey != null && rawKey.Length == Prefix.Length + RandomLength && rawKey.StartsWith(Prefix, StringComparison.Ordinal);
}
