using Squid.Message.Attributes;
using Squid.Message.Enums;
using Squid.Message.Models.Deployments.Project;
using Squid.Message.Response;

namespace Squid.Message.Commands.Deployments.Project;

/// <summary>Gives people and teams a role on one project, all of them or none.</summary>
[RequiresPermission(Permission.ProjectAccessEdit)]
[MessageSummary("Give people and teams a role on a project.")]
[ChangeRisk(ChangeRisk.High)]
[HumanOnly]
public class AddProjectRolesCommand : ICommand, ISpaceScoped, IProjectRoleSettings
{
    public int? SpaceId { get; set; }

    [ResourceScope(ResourceKind.Project)]
    public int ProjectId { get; set; }

    [ResourceScopeExempt("accounts belong to no space")]
    public List<int> UserIds { get; set; } = [];

    [ResourceScopeExempt("who is given the role, not what is acted on; a team of another space is not found")]
    public List<int> TeamIds { get; set; } = [];

    [ResourceScopeExempt("roles belong to no space; the caller must hold what the role gives")]
    public int UserRoleId { get; set; }

    public bool AllEnvironments { get; set; }

    [ResourceScopeExempt("the scope being given with the role; the caller must hold the role's permissions there")]
    public List<int> EnvironmentIds { get; set; } = [];
}

public class AddProjectRolesResponse : SquidResponse<AddProjectRolesResponseData>
{
}

public class AddProjectRolesResponseData
{
    public List<ProjectRoleDto> Roles { get; set; } = [];
}
