using System.Text.Json.Serialization;
using Squid.Message.Response;
using Squid.Message.Attributes;
using Squid.Message.Enums;

namespace Squid.Message.Commands.Account;

[MessageSummary("Change a user's password.")]
[ChangeRisk(ChangeRisk.High)]
[HumanOnly]
public class ChangePasswordCommand : ICommand
{
    public int UserId { get; set; }
    [SecretField] public string? CurrentPassword { get; set; }
    [SecretField] public string NewPassword { get; set; }
}

public class ChangePasswordResponse : SquidResponse
{
    /// <summary>The sign-in to carry on with: the change ended the one it was made with. Left out of every other answer: a reset of somebody else, or a change made with an API key.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public ChangePasswordResponseData Data { get; set; }
}

public class ChangePasswordResponseData
{
    [SecretField] public string AccessToken { get; set; }

    public DateTime ExpiresAtUtc { get; set; }
}
