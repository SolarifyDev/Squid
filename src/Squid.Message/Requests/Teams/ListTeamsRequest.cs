using Squid.Message.Attributes;
using Squid.Message.Enums;
using Squid.Message.Models.Teams;
using Squid.Message.Response;

namespace Squid.Message.Requests.Teams;

/// <summary>
/// One page of the teams of space <see cref="SpaceId"/> together with the system teams every space shares, in id order. Like the legacy team
/// list, the space is named in the query string and the permission is checked at system level.
/// </summary>
[RequiresPermission(Permission.TeamView)]
[SpaceLevelResource("users, teams and roles are administered per space, not per project or environment")]
[MessageSummary("List the teams of a space.")]
public class ListTeamsRequest : PagedRequest, IRequest
{
    [LocatesSpace]
    public int SpaceId { get; set; }
}

public class ListTeamsResponse : SquidResponse<PagedResult<TeamDto>>
{
}
