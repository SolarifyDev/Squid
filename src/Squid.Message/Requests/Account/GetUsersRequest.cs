using Squid.Message.Attributes;
using Squid.Message.Enums;
using Squid.Message.Models.Account;
using Squid.Message.Response;

namespace Squid.Message.Requests.Account;

[RequiresPermission(Permission.UserView)]
[SpaceLevelResource("users, teams and roles are administered per space, not per project or environment")]
[MessageSummary("List the users.")]
public class GetUsersRequest : IRequest
{
}

public class GetUsersResponse : SquidResponse<List<UserAccountDto>>
{
}
