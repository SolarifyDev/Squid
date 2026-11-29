using Squid.Message.Attributes;
using Squid.Message.Enums;
using Squid.Message.Models.Teams;
using Squid.Message.Response;

namespace Squid.Message.Requests.Teams;

[RequiresPermission(Permission.TeamView)]
public class GetTeamsRequest : IRequest, ISpaceScoped
{
    public int SpaceId { get; set; }

    int? ISpaceScoped.SpaceId => SpaceId == 0 ? null : SpaceId;
}

public class GetTeamsResponse : SquidResponse<List<TeamDto>>
{
}
