using Squid.Message.Attributes;
using Squid.Message.Enums;
using Squid.Message.Models.Authorization;
using Squid.Message.Response;

namespace Squid.Message.Requests.Authorization;

/// <summary>One page of the roles assigned to a team, in any space, in id order; a team that does not exist is not found.</summary>
[RequiresPermission(Permission.TeamView)]
[MessageSummary("List the role assignments of a team.")]
public class ListTeamRoleAssignmentsRequest : PagedRequest, IRequest
{
    [FromRouteValue("id")]
    [ResourceScope(ResourceKind.Team)]
    public int TeamId { get; set; }
}

public class ListTeamRoleAssignmentsResponse : SquidResponse<PagedResult<ScopedUserRoleDto>>
{
}
