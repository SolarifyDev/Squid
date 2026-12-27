namespace Squid.Message.Models.Deployments.Project;

/// <summary>A person or a team that can be given a role on a project: one of the two ids is set.</summary>
public class ProjectAccessCandidateDto
{
    public int? UserId { get; set; }

    public int? TeamId { get; set; }

    public string Name { get; set; }

    /// <summary>An account of a program, not of a person.</summary>
    public bool IsService { get; set; }

    /// <summary>False for somebody who was found by their user name and does not belong to the project's space.</summary>
    public bool InSpace { get; set; }
}
