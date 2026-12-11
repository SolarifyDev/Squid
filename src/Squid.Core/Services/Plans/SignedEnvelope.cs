using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.WebUtilities;

namespace Squid.Core.Services.Plans;

/// <summary>
/// The signed text the server hands a client to bring back later (plan tokens, MCP request states):
/// <c>&lt;prefix&gt;.&lt;base64url(payload JSON)&gt;.&lt;base64url(HMAC-SHA256(K, prefix + "." + payload segment))&gt;</c>. Reading checks the
/// format, the prefix and the signature (in constant time) before it reads anything in the payload. Each use has its own prefix and its own key.
/// </summary>
public static class SignedEnvelope
{
    public static string Write<T>(string prefix, byte[] key, T payload, JsonSerializerOptions options)
    {
        var body = WebEncoders.Base64UrlEncode(JsonSerializer.SerializeToUtf8Bytes(payload, options));

        return $"{prefix}.{body}.{WebEncoders.Base64UrlEncode(Sign(prefix, key, body))}";
    }

    /// <summary>The payload of <paramref name="text"/>; null when it is not text this key signed under this prefix.</summary>
    public static T Read<T>(string prefix, byte[] key, string text, JsonSerializerOptions options) where T : class
    {
        var parts = text?.Split('.') ?? [];

        if (parts.Length != 3 || parts[0] != prefix || !SignatureMatches(prefix, key, parts[1], parts[2])) return null;

        return Deserialize<T>(parts[1], options);
    }

    private static bool SignatureMatches(string prefix, byte[] key, string body, string signature) => TryDecode(signature) is { } given && CryptographicOperations.FixedTimeEquals(given, Sign(prefix, key, body));

    private static byte[] Sign(string prefix, byte[] key, string body) => HMACSHA256.HashData(key, Encoding.ASCII.GetBytes($"{prefix}.{body}"));

    // Only reached once the signature matched, so a payload that fails to read is one this server never wrote.
    private static T Deserialize<T>(string body, JsonSerializerOptions options) where T : class
    {
        try
        {
            return JsonSerializer.Deserialize<T>(WebEncoders.Base64UrlDecode(body), options);
        }
        catch (Exception ex) when (ex is JsonException or FormatException)
        {
            return null;
        }
    }

    private static byte[] TryDecode(string segment)
    {
        try
        {
            return WebEncoders.Base64UrlDecode(segment);
        }
        catch (FormatException)
        {
            return null;
        }
    }
}
