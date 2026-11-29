using Squid.Message.Attributes;
using Squid.Message.Contracts;
using Squid.Message.Enums;
using Squid.Message.Response;

namespace Squid.Message.Commands.Account;

/// <summary>Revokes one key of a user. A key that does not belong to that user is not found.</summary>
[RequiresPermission(Permission.UserEdit, UnlessSelf = true)]
public class DeleteUserApiKeyCommand : ICommand, IUserScoped
{
    /// <summary>The owner of the key; null means the caller.</summary>
    public int? UserId { get; set; }

    public int Id { get; set; }
}

public class DeleteUserApiKeyResponse : SquidResponse
{
}
