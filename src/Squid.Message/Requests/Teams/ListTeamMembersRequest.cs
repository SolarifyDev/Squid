using Squid.Message.Attributes;
using Squid.Message.Enums;
using Squid.Message.Models.Teams;
using Squid.Message.Response;

namespace Squid.Message.Requests.Teams;

/// <summary>One page of a team's members, in user id order; a team that does not exist is not found.</summary>
[RequiresPermission(Permission.TeamView)]
[MessageSummary("List the members of a team.")]
public class ListTeamMembersRequest : PagedRequest, IRequest
{
    [FromRouteValue("id")]
    [ResourceScope(ResourceKind.Team)]
    public int TeamId { get; set; }
}

public class ListTeamMembersResponse : SquidResponse<PagedResult<TeamMemberDto>>
{
}
