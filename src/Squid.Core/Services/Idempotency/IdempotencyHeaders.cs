using System.Text.RegularExpressions;

namespace Squid.Core.Services.Idempotency;

/// <summary>The HTTP surface of idempotency: the request header a caller sends, the response header a replay carries, and the key's shape.</summary>
public static partial class IdempotencyHeaders
{
    /// <summary>IETF <c>draft-ietf-httpapi-idempotency-key-header</c>; the same name Stripe uses.</summary>
    public const string Key = "Idempotency-Key";

    public const string Replayed = "Idempotent-Replayed";

    public const int MaxKeyLength = 128;

    public const string KeyPattern = "^[A-Za-z0-9_.:-]+$";

    public const string KeyDescription = "Optional. A key of 1-128 letters, digits, '_', '.', ':' or '-'. A command retried with the same key and the same request runs once and answers the same response again; the same key with a different request is refused.";

    public static bool IsValidKey(string key) => key is { Length: > 0 and <= MaxKeyLength } && KeyShape().IsMatch(key);

    [GeneratedRegex(KeyPattern)]
    private static partial Regex KeyShape();
}
