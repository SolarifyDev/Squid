using Squid.Message.Attributes;
using Squid.Message.Enums;
using Squid.Message.Models.Account;
using Squid.Message.Response;

namespace Squid.Message.Commands.Account;

[RequiresPermission(Permission.UserEdit)]
[SpaceLevelResource("users, teams and roles are administered per space, not per project or environment")]
[MessageSummary("Create a user or a service account.")]
[ChangeRisk(ChangeRisk.High)]
[HumanOnly]
public class CreateUserCommand : ICommand
{
    public string UserName { get; set; }

    [SecretField] public string Password { get; set; }

    public string? DisplayName { get; set; }

    /// <summary>Creates a service account: it never logs in, has no password (<see cref="Password"/> is ignored) and is used through API keys only.</summary>
    public bool IsService { get; set; }
}

public class CreateUserResponse : SquidResponse<CreateUserResponseData>
{
}

public class CreateUserResponseData
{
    public bool IsSucceeded { get; set; }

    public UserAccountDto UserAccount { get; set; }
}
