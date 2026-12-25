using System.Text.Json.Serialization;
using Squid.Message.Constants;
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
    public string Stage { get; set; } = LoginStages.Authenticated;

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    [SecretField] public string AccessToken { get; set; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public DateTime? ExpiresAtUtc { get; set; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    [SecretField] public string ChallengeToken { get; set; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public DateTimeOffset? ChallengeExpiresAtUtc { get; set; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string FactorType { get; set; }

    public UserAccountDto UserAccount { get; set; }

    public bool MustChangePassword { get; set; }
}
