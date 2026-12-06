using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Squid.Core.Services.Plans.Exceptions;
using Squid.Core.Settings.Authentication;
using Squid.Message.Models.Plans;

namespace Squid.Core.Services.Plans;

/// <summary>
/// Seals and opens the request state the MCP endpoint hands a client when it sends a person to enter secrets (MRTR, URL mode): a
/// <see cref="SignedEnvelope"/> under its own <see cref="Prefix"/> and <see cref="KeyInfo"/>, so it is never a plan token or a confirmation state.
/// Opening it checks the signature, the version and the expiry, then that it was asked of this caller about this very tool call; only then are
/// the slots it names put back into the plan.
/// </summary>
public sealed class McpSecretStateCodec(JwtSymmetricKeySetting jwtKey) : ISingletonDependency
{
    public const string Prefix = "sqs1";

    public const string KeyInfo = "squid:mcp-secret-state:v1";

    private static readonly JsonSerializerOptions PayloadOptions = new() { WriteIndented = false };

    private readonly Lazy<byte[]> _key = new(() => JwtDerivedKey.Derive(jwtKey?.Value, KeyInfo));

    public string Seal(McpSecretStatePayload payload) => SignedEnvelope.Write(Prefix, _key.Value, payload, PayloadOptions);

    /// <summary>
    /// The payload of <paramref name="state"/> when it is valid now for this caller and tool call; otherwise <see
    /// cref="McpRequestStateInvalidException"/>, never saying why.
    /// </summary>
    public McpSecretStatePayload Open(string state, McpRequestStateCaller caller, string argumentsDigest, DateTimeOffset now)
    {
        var payload = SignedEnvelope.Read<McpSecretStatePayload>(Prefix, _key.Value, state, PayloadOptions);

        if (payload?.Version != McpSecretStatePayload.CurrentVersion || DateTimeOffset.FromUnixTimeSeconds(payload.ExpiresAt) <= now || !IsFor(payload, caller, argumentsDigest))
            throw new McpRequestStateInvalidException();

        return payload;
    }

    /// <summary>The SHA-256 (hex) of a tool call: its name and the canonical JSON of its arguments.</summary>
    public static string ArgumentsDigest(string tool, IDictionary<string, JsonElement> arguments)
    {
        var document = new JsonObject { ["tool"] = tool, ["arguments"] = JsonSerializer.SerializeToNode(arguments ?? new Dictionary<string, JsonElement>()) };

        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(CanonicalJson.Of(document)))).ToLowerInvariant();
    }

    private static bool IsFor(McpSecretStatePayload payload, McpRequestStateCaller caller, string argumentsDigest) => payload.UserId == caller.UserId && payload.ApiKeyId == caller.ApiKeyId && string.Equals(payload.ArgumentsDigest, argumentsDigest, StringComparison.Ordinal);
}
