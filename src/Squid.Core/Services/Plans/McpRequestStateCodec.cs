using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Squid.Core.Services.Plans.Exceptions;
using Squid.Core.Settings.Authentication;
using Squid.Message.Models.Plans;

namespace Squid.Core.Services.Plans;

/// <summary>
/// Seals and opens the request state the MCP endpoint hands a client when it asks a person to confirm a plan (MRTR): a
/// <see cref="SignedEnvelope"/> under <see cref="Prefix"/>, signed like a plan token with a key derived from the JWT signing key under its own
/// <see cref="KeyInfo"/>, so a state is never a plan token, nor the reverse, and rotating the JWT key invalidates both. The client holds it
/// between the question and the answer and could change it, so opening it checks the signature, the version and the expiry, then that it was
/// asked of this caller about this very token, before the answer it comes back with counts.
/// </summary>
public sealed class McpRequestStateCodec(JwtSymmetricKeySetting jwtKey) : ISingletonDependency
{
    public const string Prefix = "sqm1";

    public const string KeyInfo = "squid:mcp-request-state:v1";

    private static readonly JsonSerializerOptions PayloadOptions = new() { WriteIndented = false };

    private readonly Lazy<byte[]> _key = new(() => JwtDerivedKey.Derive(jwtKey?.Value, KeyInfo));

    public string Seal(McpRequestStatePayload payload) => SignedEnvelope.Write(Prefix, _key.Value, payload, PayloadOptions);

    /// <summary>The payload of <paramref name="state"/> when it is valid now for this caller and <paramref name="token"/>; otherwise <see cref="McpRequestStateInvalidException"/>, never saying why.</summary>
    public McpRequestStatePayload Open(string state, McpRequestStateCaller caller, string token, DateTimeOffset now)
    {
        var payload = SignedEnvelope.Read<McpRequestStatePayload>(Prefix, _key.Value, state, PayloadOptions);

        if (payload?.Version != McpRequestStatePayload.CurrentVersion || DateTimeOffset.FromUnixTimeSeconds(payload.ExpiresAt) <= now || !IsFor(payload, caller, token))
            throw new McpRequestStateInvalidException();

        return payload;
    }

    /// <summary>The SHA-256 (hex) of a plan token, as a state names the token it confirms.</summary>
    public static string TokenHash(string token) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(token ?? string.Empty))).ToLowerInvariant();

    private static bool IsFor(McpRequestStatePayload payload, McpRequestStateCaller caller, string token) => payload.UserId == caller.UserId && payload.ApiKeyId == caller.ApiKeyId && string.Equals(payload.TokenHash, TokenHash(token), StringComparison.Ordinal);
}
