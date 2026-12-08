using Squid.Message.Attributes;
using Squid.Message.Contracts;
using Squid.Message.Enums;
using Squid.Message.Response;

namespace Squid.Message.Commands.Authorization;

[RequiresPermission(Permission.UserRoleEdit)]
[SpaceLevelResource("users, teams and roles are administered per space, not per project or environment")]
[MessageSummary("Delete a custom user role.")]
[ChangeRisk(ChangeRisk.High)]
public class DeleteUserRoleCommand : ICommand, ISpaceScoped
{
    public int Id { get; set; }

    // P0-D.2: see CreateUserRoleCommand — same rationale.
    public int? SpaceId { get; set; }
}

public class DeleteUserRoleResponse : SquidResponse
{
}
