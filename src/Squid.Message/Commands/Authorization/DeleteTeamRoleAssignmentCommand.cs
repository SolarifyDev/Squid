using Squid.Message.Attributes;
using Squid.Message.Contracts;
using Squid.Message.Enums;
using Squid.Message.Response;

namespace Squid.Message.Commands.Authorization;

/// <summary>Removes role assignment <see cref="ScopedUserRoleId"/> of team <see cref="TeamId"/>; an assignment of another team, or none, is not found and nothing is removed.</summary>
[RequiresPermission(Permission.TeamEdit)]
[SpaceLevelResource("users, teams and roles are administered per space, not per project or environment")]
public class DeleteTeamRoleAssignmentCommand : ICommand, ISpaceScoped
{
    [FromRouteValue("id")]
    public int TeamId { get; set; }

    [FromRouteValue("scopedRoleId")]
    public int ScopedUserRoleId { get; set; }

    public int? SpaceId { get; set; }
}

public class DeleteTeamRoleAssignmentResponse : SquidResponse
{
}
