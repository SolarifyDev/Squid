using System.Text.Json.Serialization;
using Squid.Message.Models.Publishing;

namespace Squid.Message.Models.BuiltInPackages;

/// <summary>One stored version of a built-in feed package.</summary>
public class BuiltInPackageVersionDto
{
    public int Id { get; set; }

    public int FeedId { get; set; }

    public string PackageId { get; set; }

    public string Version { get; set; }

    public string FileExtension { get; set; }

    public long SizeBytes { get; set; }

    /// <summary>SHA-256 of the file, lower-case hex.</summary>
    public string Sha256 { get; set; }

    public DateTimeOffset PublishedDate { get; set; }

    public int PublishedBy { get; set; }

    public string Source { get; set; }

    /// <summary>True for an ephemeral upload: its file is removed once its deployments end.</summary>
    public bool DeleteAfterDeploy { get; set; }

    /// <summary>When the file was removed after its deployments ended; null while it is stored. The version and everything that refers to it stay.</summary>
    public DateTimeOffset? BlobDeletedDate { get; set; }

    /// <summary>What inspection found in the package. Null when the version was pushed before inspection existed, and left out of version lists.</summary>
    public PackageFacts Facts { get; set; }

    /// <summary>How many releases of the projects the caller may see select this version. Only filled in version lists.</summary>
    public int UsedByReleaseCount { get; set; }

    /// <summary>At most 5 of those releases, newest first. Only filled in version lists.</summary>
    public List<BuiltInPackageReleaseUsageDto> UsedBy { get; set; } = new();

    /// <summary>True when a release of a project the caller may not see selects this version too, so it cannot be deleted. Only filled in version lists, and left out of the answer when false.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool IsUsedOutOfSight { get; set; }
}
