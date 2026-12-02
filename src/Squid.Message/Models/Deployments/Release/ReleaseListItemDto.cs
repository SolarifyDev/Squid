namespace Squid.Message.Models.Deployments.Release;

/// <summary>A release as the canonical release list shows it: the release, and whether it is what an environment currently runs.</summary>
public class ReleaseListItemDto : ReleaseDto
{
    /// <summary>The release is the latest successful deployment in at least one environment of its project.</summary>
    public bool IsCurrentlyDeployed { get; set; }
}
