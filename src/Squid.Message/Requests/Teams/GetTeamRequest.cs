using Squid.Message.Attributes;
using Squid.Message.Enums;
using Squid.Message.Models.Teams;
using Squid.Message.Response;

namespace Squid.Message.Requests.Teams;

[RequiresPermission(Permission.TeamView)]
[SpaceLevelResource("users, teams and roles are administered per space, not per project or environment")]
[MessageSummary("Get a team.")]
public class GetTeamRequest : IRequest
{
    [LocatesSpace(ResourceKind.Team)]
    public int Id { get; set; }
}

public class GetTeamResponse : SquidResponse<TeamDto>
{
}
