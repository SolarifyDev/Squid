using Squid.Message.Attributes;
using Squid.Message.Enums;
using Squid.Message.Models.Teams;
using Squid.Message.Response;

namespace Squid.Message.Requests.Teams;

/// <summary>One page of a team's members, in user id order; a team that does not exist is not found.</summary>
[RequiresPermission(Permission.TeamView)]
[SpaceLevelResource("users, teams and roles are administered per space, not per project or environment")]
public class ListTeamMembersRequest : PagedRequest, IRequest
{
    [FromRouteValue("id")]
    public int TeamId { get; set; }
}

public class ListTeamMembersResponse : SquidResponse<PagedResult<TeamMemberDto>>
{
}
