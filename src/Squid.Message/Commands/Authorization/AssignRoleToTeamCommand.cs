using Squid.Message.Attributes;
using Squid.Message.Contracts;
using Squid.Message.Enums;
using Squid.Message.Models.Authorization;
using Squid.Message.Response;

namespace Squid.Message.Commands.Authorization;

[RequiresPermission(Permission.TeamEdit)]
[MessageSummary("Assign a user role to a team, optionally limited to projects and environments.")]
[ChangeRisk(ChangeRisk.High)]
[HumanOnly]
public class AssignRoleToTeamCommand : ICommand, ISpaceScoped, IRoleScope
{
    [ResourceScope(ResourceKind.Team)]
    public int TeamId { get; set; }
    public int UserRoleId { get; set; }

    /// <summary>The projects, environments and project groups the role is limited to from the start. A list left out limits nothing.</summary>
    [ResourceScopeExempt("the scope being assigned to the role, not a resource the message acts on")]
    public List<int> ProjectIds { get; set; } = new();
    [ResourceScopeExempt("the scope being assigned to the role, not a resource the message acts on")]
    public List<int> EnvironmentIds { get; set; } = new();
    [ResourceScopeExempt("the scope being assigned to the role, not a resource the message acts on")]
    public List<int> ProjectGroupIds { get; set; } = new();

    // P0-D.2: ISpaceScoped required so SpaceIdInjectionSpecification injects the header
    // value. Without this, a TeamEdit holder in any space could body-supply SpaceId and
    // pass the permission check in a space they don't actually have TeamEdit in.
    public int? SpaceId { get; set; }
}

public class AssignRoleToTeamResponse : SquidResponse<ScopedUserRoleDto>
{
}
