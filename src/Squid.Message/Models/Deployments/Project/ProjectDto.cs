namespace Squid.Message.Models.Deployments.Project;

public class ProjectDto
{
    public int Id { get; set; }

    public string Name { get; set; }

    public string Slug { get; set; }

    public bool IsDisabled { get; set; }

    public int VariableSetId { get; set; }

    public int DeploymentProcessId { get; set; }

    public int ProjectGroupId { get; set; }

    public int LifecycleId { get; set; }

    public bool AutoCreateRelease { get; set; }

    public string Json { get; set; }

    public List<int> IncludedLibraryVariableSetIds { get; set; } = new();

    public bool DiscreteChannelRelease { get; set; }

    public int? ClonedFromProjectId { get; set; }

    public int SpaceId { get; set; }

    public DateTimeOffset LastModifiedDate { get; set; }

    public bool AllowIgnoreChannelRules { get; set; }

    /// <summary>The channel a release goes to when none is named; null when the project has none.</summary>
    public int? DefaultChannelId { get; set; }
}

