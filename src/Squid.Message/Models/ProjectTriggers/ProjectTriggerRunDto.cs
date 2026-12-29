namespace Squid.Message.Models.ProjectTriggers;

public sealed class ProjectTriggerRunDto
{
    public long Id { get; set; }

    public int TriggerId { get; set; }

    public int Revision { get; set; }

    public int ExecutionUserId { get; set; }

    public string TriggerType { get; set; }

    public string GitBranch { get; set; }

    public string GitCommit { get; set; }

    public string GitRepositoryKey { get; set; }

    public string GitRepositoryUrl { get; set; }

    public string ActionType { get; set; }

    public DateTimeOffset ObservedAt { get; set; }

    public DateTimeOffset? ScheduledAt { get; set; }

    public DateTimeOffset? CompletedAt { get; set; }

    public string Status { get; set; }

    public string Reason { get; set; }

    public int Attempts { get; set; }

    public int? EnvironmentId { get; set; }

    public int? MachineId { get; set; }

    public int? BaselineDeploymentId { get; set; }

    public int? ReleaseId { get; set; }

    public int? DeploymentId { get; set; }

    public int? TaskId { get; set; }

    /// <summary>
    /// External Feed runs only: the monitored package sources and the version each source reported for this run. Runs recorded before
    /// the richer evidence was introduced may lack the source identifiers while still carrying the version.
    /// </summary>
    public List<ProjectTriggerDiscoveredPackageDto> DiscoveredPackages { get; set; }
}

public sealed class ProjectTriggerDiscoveredPackageDto
{
    public string ActionName { get; set; }

    public string PackageReferenceName { get; set; }

    public string PackageId { get; set; }

    public int? FeedId { get; set; }

    public string Version { get; set; }
}
