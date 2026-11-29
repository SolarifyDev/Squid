namespace Squid.Message.Models.BuiltInPackages;

/// <summary>A release that selects a built-in package version.</summary>
public class BuiltInPackageReleaseUsageDto
{
    public int ProjectId { get; set; }

    public string ProjectName { get; set; }

    public int ReleaseId { get; set; }

    public string ReleaseVersion { get; set; }
}
