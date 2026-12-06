using Squid.Message.Attributes;
using Squid.Message.Enums;
using Squid.Message.Enums.Account;
using Squid.Message.Models.Account;
using Squid.Message.Response;

namespace Squid.Message.Requests.Account;

/// <summary>One page of every key in the system that is not revoked, newest first, optionally filtered.</summary>
[SpaceLevelResource("API keys belong to a user account, which lives outside every space; no project, environment or project group scope applies")]
[RequiresPermission(Permission.UserView)]
[MessageSummary("List every API key that is not revoked.")]
public class ListApiKeysRequest : PagedRequest, IRequest
{
    public const int DefaultExpiringWithinDays = 14;

    public const int MaxExpiringWithinDays = 365;

    /// <summary>Keeps the keys whose purpose (description) contains this text, ignoring case.</summary>
    public string? Purpose { get; set; }

    /// <summary>Keeps the keys of this user.</summary>
    public int? UserId { get; set; }

    public ApiKeyState? State { get; set; }

    /// <summary>The window of <see cref="ApiKeyState.Expiring"/>, in days from now.</summary>
    public int ExpiringWithinDays { get; set; } = DefaultExpiringWithinDays;
}

public class ListApiKeysResponse : SquidResponse<PagedResult<ApiKeySummaryDto>>
{
}
