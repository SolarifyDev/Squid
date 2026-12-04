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
}
