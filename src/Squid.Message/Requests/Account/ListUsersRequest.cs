using Squid.Message.Attributes;
using Squid.Message.Enums;
using Squid.Message.Models.Account;
using Squid.Message.Response;

namespace Squid.Message.Requests.Account;

/// <summary>One page of the user accounts that are not system accounts, in id order.</summary>
[RequiresPermission(Permission.UserView)]
[SpaceLevelResource("users, teams and roles are administered per space, not per project or environment")]
[MessageSummary("List the users.")]
public class ListUsersRequest : PagedRequest, IRequest
{
}

public class ListUsersResponse : SquidResponse<PagedResult<UserAccountDto>>
{
}
