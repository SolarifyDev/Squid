using System.Text.Json.Serialization;

namespace Squid.Message.Models.Plans;

/// <summary>
/// What the request state of an MCP confirmation carries (the opaque state an MCP client echoes back with a person's answer when the server asked
/// it to confirm a plan): the plan, the caller it was asked of, a hash of the plan token it confirms, and when it expires (the token's own
/// expiry). Ids, hashes and times only, so the readable payload leaks nothing. The JSON names and the declaration order are part of the format.
/// </summary>
public sealed class McpRequestStatePayload
{
    public const int CurrentVersion = 1;

    [JsonPropertyName("v")]
    public int Version { get; init; } = CurrentVersion;

    [JsonPropertyName("plan")]
    public string PlanId { get; init; }

    [JsonPropertyName("sub")]
    public int UserId { get; init; }

    /// <summary>The API key the confirmation was asked with; null for a signed-in session.</summary>
    [JsonPropertyName("key")]
    public int? ApiKeyId { get; init; }

    /// <summary>The SHA-256 (hex) of the plan token the confirmation is for.</summary>
    [JsonPropertyName("th")]
    public string TokenHash { get; init; }

    [JsonPropertyName("exp")]
    public long ExpiresAt { get; init; }
}
