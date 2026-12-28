namespace Squid.Message.Models.Deployments.Project;

/// <summary>A role held on one project, by one person or one team.</summary>
public class ProjectRoleDto
{
    public int Id { get; set; }

    public int? UserId { get; set; }

    public int? TeamId { get; set; }

    /// <summary>The name of the person or the team.</summary>
    public string HolderName { get; set; }

    public int UserRoleId { get; set; }

    public string UserRoleName { get; set; }

    public bool AllEnvironments => EnvironmentIds.Count == 0;

    public List<int> EnvironmentIds { get; set; } = [];
}
