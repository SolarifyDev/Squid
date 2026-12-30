using Squid.Message.Attributes;
using Squid.Message.Models.Account;
using Squid.Message.Response;

namespace Squid.Message.Requests.Account;

[MessageSummary("Get the currently signed-in user's two-factor authentication status.")]
public class GetMyMfaStatusRequest : IRequest
{
}

public class GetMyMfaStatusResponse : SquidResponse<MfaStatusDto>
{
}
