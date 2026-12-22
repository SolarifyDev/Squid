using Squid.Message.Attributes;
using Squid.Message.Enums;
using Squid.Message.Models.Account;
using Squid.Message.Response;

namespace Squid.Message.Requests.Authentication;

[RequiresPermission(Permission.AdministerSystem)]
[SpaceLevelResource("system-level administration outside any project or environment")]
[MessageSummary("Get instance-wide authentication and two-factor enforcement settings.")]
public class GetAuthenticationSettingsRequest : IRequest
{
}

public class GetAuthenticationSettingsResponse : SquidResponse<AuthenticationSettingsDto>
{
}
