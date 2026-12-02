using Squid.Message.Attributes;
using Squid.Message.Enums;
using Squid.Message.Models.Authorization;
using Squid.Message.Response;

namespace Squid.Message.Requests.Authorization;

/// <summary>One page of the user roles, built-in and custom, in id order.</summary>
[RequiresPermission(Permission.UserRoleView)]
[SpaceLevelResource("users, teams and roles are administered per space, not per project or environment")]
[MessageSummary("List the user roles.")]
public class ListUserRolesRequest : PagedRequest, IRequest
{
}

public class ListUserRolesResponse : SquidResponse<PagedResult<UserRoleDto>>
{
}
