using System.Text.Json.Serialization;
using Squid.Message.Enums.AiAgents;

namespace Squid.Message.Models.BuiltInPackages;

/// <summary>
/// What a package upload ticket carries: who asked for it, where the file goes and what the file is. The JSON names and the declaration order
/// (the serialized order) are part of the ticket format.
/// </summary>
public sealed class PackageUploadTicketPayload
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

    /// <summary>Whether an AI agent asked for the ticket, and through which entry; recorded with the upload.</summary>
    [JsonPropertyName("org")]
    public CallerOrigin Origin { get; init; }

    [JsonPropertyName("sp")]
    public int SpaceId { get; init; }

    [JsonPropertyName("pkg")]
    public string PackageId { get; init; }

    /// <summary>Null when the package's version rule picks the version.</summary>
    [JsonPropertyName("ver")]
    public string PackageVersion { get; init; }

    [JsonPropertyName("size")]
    public long SizeBytes { get; init; }

    /// <summary>Lower-case hex.</summary>
    [JsonPropertyName("sha")]
    public string Sha256 { get; init; }

    /// <summary>Unix seconds.</summary>
    [JsonPropertyName("exp")]
    public long ExpiresAt { get; init; }
}
