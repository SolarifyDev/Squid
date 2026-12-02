using Squid.Message.Attributes;
using Squid.Message.Enums;
using Squid.Message.Models.Authorization;
using Squid.Message.Response;

namespace Squid.Message.Requests.Authorization;

[RequiresPermission(Permission.UserRoleView)]
[SpaceLevelResource("users, teams and roles are administered per space, not per project or environment")]
[MessageSummary("List the user roles.")]
public class GetUserRolesRequest : IRequest
{
}

public class GetUserRolesResponse : SquidResponse<List<UserRoleDto>>
{
}
