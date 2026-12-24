namespace Squid.Message.Models.Deployments.Project;

/// <summary>What the caller may do with one project. A permission that is not listed is not held on it.</summary>
public class MyProjectPermissionsDto
{
    public int ProjectId { get; set; }

    public List<MyProjectPermissionDto> Permissions { get; set; } = [];
}

public class MyProjectPermissionDto
{
    public string Permission { get; set; }

    public bool AllEnvironments => EnvironmentIds.Count == 0;

    /// <summary>The only environments it is held in; empty when it is held in all of them.</summary>
    public List<int> EnvironmentIds { get; set; } = [];

    /// <summary>False when it is held only because the project is open to the members of its space: that shows the project, its releases and where they run, and nothing more.</summary>
    public bool ThroughRole { get; set; }
}
