namespace Squid.Message.Models.Deployments.Project;

/// <summary>What the caller may do with one project: what their roles give them, and what being a member of the space of an open project adds.</summary>
public class MyProjectPermissionsDto
{
    public int ProjectId { get; set; }

    /// <summary>What roles give, and where. A permission that is not listed is given by none.</summary>
    public List<MyProjectPermissionDto> Permissions { get; set; } = [];

    /// <summary>
    /// What being a member of the space of an open project adds, in every environment. A permission is listed unless one of the roles gives it in every environment:
    /// where a role gives it in some, those are the role's own and membership adds the others. It shows the project, its releases and where they run, and nothing more.
    /// </summary>
    public List<string> AsMember { get; set; } = [];
}

public class MyProjectPermissionDto
{
    public string Permission { get; set; }

    public bool AllEnvironments => EnvironmentIds.Count == 0;

    /// <summary>The only environments roles give it in; empty when one gives it in all of them.</summary>
    public List<int> EnvironmentIds { get; set; } = [];
}
