using Squid.Message.Models.Account;
using Squid.Message.Response;
using Squid.Message.Attributes;

namespace Squid.Message.Requests.Account;

[MessageSummary("Get the signed-in user.")]
public class GetCurrentUserRequest : IRequest
{
    public int UserId { get; set; }
}

public class GetCurrentUserResponse : SquidResponse<UserAccountDto?>
{
}
