namespace Squid.Message.Models.Deployments.Project;

/// <summary>Somebody who can see a project, and why.</summary>
public class ProjectPersonDto
{
    public int UserId { get; set; }

    public string Name { get; set; }

    /// <summary>An account of a program, not of a person.</summary>
    public bool IsService { get; set; }

    /// <summary>Every role that counts on the project.</summary>
    public List<ProjectAccessSourceDto> Roles { get; set; } = [];

    /// <summary>
    /// What being a member of the space of an open project adds, in every environment. A permission is listed unless one of the roles gives it in every environment:
    /// where a role gives it in some, those are the role's own and membership adds the others.
    /// </summary>
    public List<string> AsMember { get; set; } = [];
}

/// <summary>A role that counts on a project for one person, and where it comes from.</summary>
public class ProjectAccessSourceDto
{
    /// <summary>The role as it was given: one id for everybody of a team.</summary>
    public int Id { get; set; }

    public int UserRoleId { get; set; }

    public string UserRoleName { get; set; }

    /// <summary>The team it is held through; null when the person holds it themself.</summary>
    public int? TeamId { get; set; }

    public string TeamName { get; set; }

    /// <summary>Held on this project by name, so it counts whoever the project is open to.</summary>
    public bool NamesTheProject { get; set; }

    public bool AllEnvironments => EnvironmentIds.Count == 0;

    public List<int> EnvironmentIds { get; set; } = [];

    /// <summary>What the role allows here. With <c>AdministerSystem</c> among them it allows everything.</summary>
    public List<string> Permissions { get; set; } = [];
}

/// <summary>What another setting of who a project is open to would change for one person.</summary>
public class ProjectAccessChangeDto
{
    public int UserId { get; set; }

    public string Name { get; set; }

    public bool IsService { get; set; }

    public bool SeesItNow { get; set; }

    public bool WouldSeeIt { get; set; }

    /// <summary>The roles that count now and would not any more.</summary>
    public List<ProjectAccessSourceDto> LostRoles { get; set; } = [];

    /// <summary>The roles that do not count now and would.</summary>
    public List<ProjectAccessSourceDto> GainedRoles { get; set; } = [];

    /// <summary>What membership of the space adds now, as in <see cref="ProjectPersonDto.AsMember"/>, and would not any more.</summary>
    public List<string> LostAsMember { get; set; } = [];

    /// <summary>What membership of the space would add, as in <see cref="ProjectPersonDto.AsMember"/>, and does not now.</summary>
    public List<string> GainedAsMember { get; set; } = [];
}
