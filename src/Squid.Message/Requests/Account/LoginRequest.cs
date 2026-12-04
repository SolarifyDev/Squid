using Squid.Message.Models.Account;
using Squid.Message.Response;
using Squid.Message.Attributes;

namespace Squid.Message.Requests.Account;

[MessageSummary("Sign in with a user name and password.")]
public class LoginRequest : IRequest
{
    public string UserName { get; set; }

    [SecretField] public string Password { get; set; }
}

public class LoginResponse : SquidResponse<LoginResponseData>
{
}

public class LoginResponseData
{
    [SecretField] public string AccessToken { get; set; }

    public DateTime ExpiresAtUtc { get; set; }

    public UserAccountDto UserAccount { get; set; }

    public bool MustChangePassword { get; set; }
}
