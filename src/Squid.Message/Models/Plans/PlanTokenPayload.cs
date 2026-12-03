using System.Text.Json.Serialization;
using Squid.Message.Enums;
using Squid.Message.Enums.AiAgents;

namespace Squid.Message.Models.Plans;

/// <summary>
/// What a plan token carries: ids, hashes and times only, never a value from the request, so the readable payload leaks nothing. The JSON
/// names and the declaration order (which is the serialized order) are part of the token format.
/// </summary>
public sealed class PlanTokenPayload
{
    public const int CurrentVersion = 1;

    [JsonPropertyName("v")]
    public int Version { get; init; } = CurrentVersion;

    /// <summary>128 random bits, base64url: the one-use id of the plan.</summary>
    [JsonPropertyName("jti")]
    public string Id { get; init; }

    [JsonPropertyName("sub")]
    public int UserId { get; init; }

    /// <summary>The API key the plan was made with; null for a signed-in session.</summary>
    [JsonPropertyName("key")]
    public int? ApiKeyId { get; init; }

    [JsonPropertyName("org")]
    public CallerOrigin Origin { get; init; }

    /// <summary>The space the plan works in; 0 for none.</summary>
    [JsonPropertyName("sp")]
    public int SpaceId { get; init; }

    /// <summary>The keyed hash (hex) of the plan request as sent.</summary>
    [JsonPropertyName("rh")]
    public string RequestHash { get; init; }

    /// <summary>The hash (hex) of the versions of every existing resource the plan names.</summary>
    [JsonPropertyName("sf")]
    public string StateFingerprint { get; init; }

    [JsonPropertyName("risk")]
    public ChangeRisk Risk { get; init; }

    /// <summary>Whether a person must confirm the plan (in the AI agent's own harness) before an AI agent applies it.</summary>
    [JsonPropertyName("cnf")]
    public bool RequiresConfirmation { get; init; }

    [JsonPropertyName("n")]
    public int Operations { get; init; }

    /// <summary>Unix seconds.</summary>
    [JsonPropertyName("iat")]
    public long IssuedAt { get; init; }

    /// <summary>Unix seconds.</summary>
    [JsonPropertyName("exp")]
    public long ExpiresAt { get; init; }
}
