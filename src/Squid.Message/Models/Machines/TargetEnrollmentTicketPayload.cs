using System.Text.Json.Serialization;
using Squid.Message.Enums;
using Squid.Message.Enums.AiAgents;

namespace Squid.Message.Models.Machines;

/// <summary>
/// What a target enrollment ticket carries: who issued it, and the one registration it authorizes. The JSON names and the declaration order (the
/// serialized order) are part of the ticket format.
/// </summary>
public sealed class TargetEnrollmentTicketPayload
{
    public const int CurrentVersion = 1;

    [JsonPropertyName("v")]
    public int Version { get; init; } = CurrentVersion;

    /// <summary>128 random bits, hex: the one-use id of the ticket.</summary>
    [JsonPropertyName("jti")]
    public string Id { get; init; }

    [JsonPropertyName("sub")]
    public int UserId { get; init; }

    /// <summary>The API key the ticket was issued to; null for a signed-in session.</summary>
    [JsonPropertyName("key")]
    public int? ApiKeyId { get; init; }

    [JsonPropertyName("org")]
    public CallerOrigin Origin { get; init; }

    [JsonPropertyName("sp")]
    public int SpaceId { get; init; }

    [JsonPropertyName("kind")]
    public CommunicationStyle Kind { get; init; }

    [JsonPropertyName("env")]
    public List<int> EnvironmentIds { get; init; } = [];

    [JsonPropertyName("roles")]
    public List<string> Roles { get; init; } = [];

    /// <summary>Null when the ticket leaves the name to the agent.</summary>
    [JsonPropertyName("name")]
    public string MachineName { get; init; }

    /// <summary>The subscription id the install command gives the agent; null when the agent makes its own (a Tentacle).</summary>
    [JsonPropertyName("subid")]
    public string SubscriptionId { get; init; }

    /// <summary>Listening Tentacle: the host the registration's address must name; null when the ticket leaves it to the agent.</summary>
    [JsonPropertyName("lhost")]
    public string ListeningHostName { get; init; }

    /// <summary>Unix seconds.</summary>
    [JsonPropertyName("exp")]
    public long ExpiresAt { get; init; }
}

/// <summary>The caller a target enrollment ticket was issued to, as the registration authenticates it: the ticket's payload and the user's name.</summary>
/// <summary>
/// The caller a target enrollment ticket authenticates: the ticket's payload, and who the call acts as. A ticket that already enrolled its target
/// (or was revoked) acts with the ticket's own standing (<see cref="ActsAsTicket"/>), as the internal service account the bootstrap key belongs
/// to, so the target it enrolled re-registers whatever became of its creator's account; any other ticket acts as its creator.
/// </summary>
public sealed record TargetEnrollmentTicketCaller(TargetEnrollmentTicketPayload Ticket, int UserId, string UserName, bool ActsAsTicket);

/// <summary>The audit references of a target enrollment ticket's events: the ticket (by id, never itself) and what it binds; the target it enrolled once it did.</summary>
public sealed record TargetEnrollmentEventReferences
{
    public string TicketId { get; init; }

    public string Kind { get; init; }

    public List<int> EnvironmentIds { get; init; } = [];

    public List<string> Roles { get; init; } = [];

    public string MachineName { get; init; }

    public DateTimeOffset ExpiresAt { get; init; }

    /// <summary>Who issued the ticket, through which API key (null for a session) and which entry (an AI agent's key, MCP).</summary>
    public int IssuedByUserId { get; init; }

    public int? IssuedByApiKeyId { get; init; }

    public string IssuedThrough { get; init; }

    public int? MachineId { get; init; }

    /// <summary>On a re-enrollment that changed the certificate: the first 12 characters of the thumbprints before and after.</summary>
    public string PreviousThumbprint { get; init; }

    public string Thumbprint { get; init; }
}
