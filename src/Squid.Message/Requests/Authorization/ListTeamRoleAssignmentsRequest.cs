using Squid.Message.Attributes;
using Squid.Message.Enums;
using Squid.Message.Models.Authorization;
using Squid.Message.Response;

namespace Squid.Message.Requests.Authorization;

/// <summary>One page of the roles assigned to a team, in any space, in id order; a team that does not exist is not found.</summary>
[RequiresPermission(Permission.TeamView)]
[SpaceLevelResource("users, teams and roles are administered per space, not per project or environment")]
public class ListTeamRoleAssignmentsRequest : PagedRequest, IRequest
{
    [FromRouteValue("id")]
    public int TeamId { get; set; }
}

public class ListTeamRoleAssignmentsResponse : SquidResponse<PagedResult<ScopedUserRoleDto>>
{
}
