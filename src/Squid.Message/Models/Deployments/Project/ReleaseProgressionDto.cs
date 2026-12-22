namespace Squid.Message.Models.Deployments.Project;

public class ReleaseProgressionDto
{
    public ReleaseProgressionReleaseDto Release { get; set; }
    public ReleaseProgressionChannelDto Channel { get; set; }
    public Dictionary<int, List<ReleaseProgressionDeploymentDto>> Deployments { get; set; }

    /// <summary>The environments the lifecycle opens to the release's channel, whichever of the project's releases, in any channel, got it that far.</summary>
    public List<int> NextDeployments { get; set; }

    /// <summary>The environments this release itself can be deployed to now; null for a caller who may not view the project's releases.</summary>
    public List<int> DeployableEnvironments { get; set; }
}

public class ReleaseProgressionReleaseDto
{
    public int Id { get; set; }
    public string Version { get; set; }
    public DateTimeOffset CreatedDate { get; set; }
    public int ChannelId { get; set; }
}

public class ReleaseProgressionChannelDto
{
    public int Id { get; set; }
    public string Name { get; set; }
}

public class ReleaseProgressionDeploymentDto
{
    public int DeploymentId { get; set; }
    public string State { get; set; }
    public string ReleaseVersion { get; set; }
    public DateTimeOffset CreatedDate { get; set; }
    public DateTimeOffset? CompletedTime { get; set; }
    public bool HasWarningsOrErrors { get; set; }
    public bool IsCurrent { get; set; }
}
