using System.Text.Json.Serialization;
using Squid.Message.Enums.AiAgents;
using Squid.Message.Enums.BuiltInPackages;

namespace Squid.Message.Models.BuiltInPackages;

/// <summary>
/// What a package upload ticket carries: who asked for it, where the file goes and what the file is. The JSON names and the declaration order
/// (the serialized order) are part of the ticket format. A page-mode ticket that names no file has no size and SHA-256 (<see cref="BindsFile"/>)
/// and carries its mode and the largest file it takes, written only for it, so a curl ticket is written exactly as before they existed.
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

    /// <summary>0 when the ticket names no file (page mode).</summary>
    [JsonPropertyName("size")]
    public long SizeBytes { get; init; }

    /// <summary>Lower-case hex; null when the ticket names no file (page mode).</summary>
    [JsonPropertyName("sha")]
    public string Sha256 { get; init; }

    /// <summary>Unix seconds.</summary>
    [JsonPropertyName("exp")]
    public long ExpiresAt { get; init; }

    [JsonPropertyName("mode")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public PackageUploadMode Mode { get; init; }

    /// <summary>The largest file a ticket that names no file takes; 0 for one that names its file (its size is the bound).</summary>
    [JsonPropertyName("max")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public long MaxSizeBytes { get; init; }

    /// <summary>
    /// The app the ticket was issued for: it stores a version of that app's own package and nothing else. 0, and not written, for a ticket of the space's packages. A server that does not know it asks
    /// for the permission on the space's packages instead.
    /// </summary>
    [JsonPropertyName("prj")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public int ProjectId { get; init; }

    /// <summary>Whether the ticket names the exact file (size and SHA-256); one that does not takes the size and SHA-256 the upload declares.</summary>
    [JsonIgnore]
    public bool BindsFile => !string.IsNullOrEmpty(Sha256);
}
