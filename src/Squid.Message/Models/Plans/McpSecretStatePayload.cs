using System.Text.Json.Serialization;

namespace Squid.Message.Models.Plans;

/// <summary>
/// What the request state of an MCP secret request carries (the opaque state an MCP client echoes back after the person was sent to enter
/// secrets): the caller it was asked of, a digest of the tool call it was asked for, the slots asked for by where they go in the plan, and when it
/// expires. Ids, hashes and times only, so the readable payload leaks nothing. The JSON names and the declaration order are part of the format.
/// </summary>
public sealed class McpSecretStatePayload
{
    public const int CurrentVersion = 1;

    [JsonPropertyName("v")]
    public int Version { get; init; } = CurrentVersion;

    [JsonPropertyName("sub")]
    public int UserId { get; init; }

    [JsonPropertyName("key")]
    public int? ApiKeyId { get; init; }

    /// <summary>The SHA-256 (hex) of the tool's name and its arguments as first sent.</summary>
    [JsonPropertyName("ad")]
    public string ArgumentsDigest { get; init; }

    [JsonPropertyName("slots")]
    public List<McpSecretStateSlot> Slots { get; init; } = [];

    [JsonPropertyName("exp")]
    public long ExpiresAt { get; init; }
}

/// <summary>A slot asked for, and the JSON pointer in the plan (<c>/operations/0/body/password</c>) whose marker it fills.</summary>
public sealed record McpSecretStateSlot([property: JsonPropertyName("id")] string SlotId, [property: JsonPropertyName("p")] string Path);
