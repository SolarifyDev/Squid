using Squid.Message.Attributes;
using Squid.Message.Enums;
using Squid.Message.Models.Authorization;
using Squid.Message.Response;

namespace Squid.Message.Requests.Authorization;

[RequiresPermission(Permission.TeamView)]
[SpaceLevelResource("users, teams and roles are administered per space, not per project or environment")]
[MessageSummary("List the role assignments of a team.")]
public class GetTeamRolesRequest : IRequest
{
    [ResourceScopeExempt("the request names no space, so only system-level roles grant it; a team is read here the way every team is listed")]
    [LocatesSpace(ResourceKind.Team)]
    public int TeamId { get; set; }
}

public class GetTeamRolesResponse : SquidResponse<List<ScopedUserRoleDto>>
{
}
