namespace Squid.Message.Models.BuiltInPackages;

/// <summary>A package of the built-in feed: its id and how many versions it has.</summary>
public class BuiltInPackageDto
{
    public string PackageId { get; set; }

    public int VersionCount { get; set; }

    public DateTimeOffset LastPublishedDate { get; set; }

    /// <summary>The highest version by the feed's version order. Versions that do not parse as a version rank below every one that does, then the newest published wins.</summary>
    public string HighestVersion { get; set; }

    /// <summary>The size of every version's file added up.</summary>
    public long TotalSizeBytes { get; set; }
}
