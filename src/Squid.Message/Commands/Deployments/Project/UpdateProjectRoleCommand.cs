using Squid.Message.Attributes;
using Squid.Message.Enums;
using Squid.Message.Models.Deployments.Project;
using Squid.Message.Response;

namespace Squid.Message.Commands.Deployments.Project;

/// <summary>Changes which role somebody holds on a project and where; a role that is not held on this project alone is not found.</summary>
[RequiresPermission(Permission.ProjectAccessEdit)]
[MessageSummary("Change the role somebody holds on a project.")]
[ChangeRisk(ChangeRisk.High)]
[HumanOnly]
public class UpdateProjectRoleCommand : ICommand, ISpaceScoped, IProjectRoleSettings
{
    public int? SpaceId { get; set; }

    [ResourceScope(ResourceKind.Project)]
    public int ProjectId { get; set; }

    [ResourceScopeExempt("only a role on the named project is found")]
    public int ProjectRoleId { get; set; }

    [ResourceScopeExempt("roles belong to no space; the caller must hold what the role gives")]
    public int UserRoleId { get; set; }

    public bool AllEnvironments { get; set; }

    [ResourceScopeExempt("the scope being given with the role; the caller must hold the role's permissions there")]
    public List<int> EnvironmentIds { get; set; } = [];
}

public class UpdateProjectRoleResponse : SquidResponse<ProjectRoleDto>
{
}
