using Squid.Message.Attributes;
using Squid.Message.Enums;
using Squid.Message.Models.Teams;
using Squid.Message.Response;

namespace Squid.Message.Requests.Teams;

[RequiresPermission(Permission.TeamView)]
[SpaceLevelResource("users, teams and roles are administered per space, not per project or environment")]
[MessageSummary("List the members of a team.")]
public class GetTeamMembersRequest : IRequest
{
    [ResourceScopeExempt("the request names no space, so only system-level roles grant it; a team is read here the way every team is listed")]
    [LocatesSpace(ResourceKind.Team)]
    public int TeamId { get; set; }
}

public class GetTeamMembersResponse : SquidResponse<List<TeamMemberDto>>
{
}
