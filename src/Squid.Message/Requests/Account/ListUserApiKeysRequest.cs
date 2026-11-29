using Squid.Message.Attributes;
using Squid.Message.Contracts;
using Squid.Message.Enums;
using Squid.Message.Response;

namespace Squid.Message.Requests.Account;

/// <summary>One page of a user's keys that are not revoked, newest first.</summary>
[RequiresPermission(Permission.UserView, UnlessSelf = true)]
public class ListUserApiKeysRequest : PagedRequest, IRequest, IUserScoped
{
    /// <summary>The owner of the keys; null means the caller.</summary>
    public int? UserId { get; set; }
}

public class ListUserApiKeysResponse : SquidResponse<PagedResult<ApiKeyDto>>
{
}
