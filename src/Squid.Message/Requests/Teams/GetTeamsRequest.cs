using Squid.Message.Attributes;
using Squid.Message.Enums;
using Squid.Message.Models.Teams;
using Squid.Message.Response;

namespace Squid.Message.Requests.Teams;

[RequiresPermission(Permission.TeamView)]
[SpaceLevelResource("users, teams and roles are administered per space, not per project or environment")]
[MessageSummary("List the teams of a space.")]
public class GetTeamsRequest : IRequest
{
    [LocatesSpace]
    public int SpaceId { get; set; }
}

public class GetTeamsResponse : SquidResponse<List<TeamDto>>
{
}
