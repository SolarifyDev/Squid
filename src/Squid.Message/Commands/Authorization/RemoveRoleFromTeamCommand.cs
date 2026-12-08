using Squid.Message.Attributes;
using Squid.Message.Contracts;
using Squid.Message.Enums;
using Squid.Message.Response;

namespace Squid.Message.Commands.Authorization;

[RequiresPermission(Permission.TeamEdit)]
[MessageSummary("Remove a user role from a team.")]
[ChangeRisk(ChangeRisk.High)]
[HumanOnly]
public class RemoveRoleFromTeamCommand : ICommand, ISpaceScoped
{
    [ResourceScope(ResourceKind.Team)]
    public int TeamId { get; set; }
    [ResourceScope(ResourceKind.ScopedUserRole)]
    public int ScopedUserRoleId { get; set; }

    // P0-D.2: injected by SpaceIdInjectionSpecification from the X-Space-Id header.
    public int? SpaceId { get; set; }
}

public class RemoveRoleFromTeamResponse : SquidResponse
{
}
