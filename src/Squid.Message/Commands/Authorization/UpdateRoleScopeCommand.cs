using Squid.Message.Attributes;
using Squid.Message.Contracts;
using Squid.Message.Enums;
using Squid.Message.Models.Authorization;
using Squid.Message.Response;

namespace Squid.Message.Commands.Authorization;

[RequiresPermission(Permission.TeamEdit)]
[MessageSummary("Change the projects and environments a team's role assignment covers.")]
[ChangeRisk(ChangeRisk.High)]
[HumanOnly]
public class UpdateRoleScopeCommand : ICommand, ISpaceScoped, IRoleScope
{
    [ResourceScope(ResourceKind.Team)]
    public int TeamId { get; set; }
    [ResourceScope(ResourceKind.ScopedUserRole)]
    public int ScopedUserRoleId { get; set; }
    [ResourceScopeExempt("the scope being assigned to the role, not a resource the message acts on")]
    public List<int> ProjectIds { get; set; } = new();
    [ResourceScopeExempt("the scope being assigned to the role, not a resource the message acts on")]
    public List<int> EnvironmentIds { get; set; } = new();
    [ResourceScopeExempt("the scope being assigned to the role, not a resource the message acts on")]
    public List<int> ProjectGroupIds { get; set; } = new();

    // P0-D.2: Populated by SpaceIdInjectionSpecification from the X-Space-Id header so
    // cross-space scope edits can't bypass the TeamEdit space check.
    public int? SpaceId { get; set; }
}

public class UpdateRoleScopeResponse : SquidResponse<ScopedUserRoleDto>
{
}
