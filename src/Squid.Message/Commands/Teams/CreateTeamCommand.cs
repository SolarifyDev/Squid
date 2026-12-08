using Squid.Message.Attributes;
using Squid.Message.Enums;
using Squid.Message.Models.Teams;
using Squid.Message.Response;

namespace Squid.Message.Commands.Teams;

[RequiresPermission(Permission.TeamCreate)]
[SpaceLevelResource("users, teams and roles are administered per space, not per project or environment")]
[MessageSummary("Create a team.")]
[ChangeRisk(ChangeRisk.High)]
public class CreateTeamCommand : ICommand
{
    public string Name { get; set; }
    public string Description { get; set; }
    [LocatesSpace]
    public int SpaceId { get; set; }
}

public class CreateTeamResponse : SquidResponse<TeamDto>
{
}
