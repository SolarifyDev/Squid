using Squid.Message.Attributes;
using Squid.Message.Contracts;
using Squid.Message.Enums;
using Squid.Message.Models.Account;
using Squid.Message.Response;

namespace Squid.Message.Requests.Account;

/// <summary>One page of a user's keys that are not revoked, newest first.</summary>
[SpaceLevelResource("API keys belong to a user account, which lives outside every space; no project, environment or project group scope applies")]
[RequiresPermission(Permission.UserView, UnlessSelf = true)]
[MessageSummary("List the API keys of a user.")]
public class ListUserApiKeysRequest : PagedRequest, IRequest, IUserScoped
{
    /// <summary>The owner of the keys; null means the caller.</summary>
    public int? UserId { get; set; }
}

public class ListUserApiKeysResponse : SquidResponse<PagedResult<ApiKeySummaryDto>>
{
}
