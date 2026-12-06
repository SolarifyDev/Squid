using Squid.Message.Attributes;
using Squid.Message.Contracts;
using Squid.Message.Enums;
using Squid.Message.Response;

namespace Squid.Message.Commands.Account;

/// <summary>Revokes one key of a user. A key that does not belong to that user is not found.</summary>
[SpaceLevelResource("API keys belong to a user account, which lives outside every space; no project, environment or project group scope applies")]
[RequiresPermission(Permission.UserEdit, UnlessSelf = true)]
[MessageSummary("Revoke an API key of a user.")]
[ChangeRisk(ChangeRisk.High)]
public class DeleteUserApiKeyCommand : ICommand, IUserScoped
{
    /// <summary>The owner of the key; null means the caller.</summary>
    public int? UserId { get; set; }

    public int Id { get; set; }
}

public class DeleteUserApiKeyResponse : SquidResponse
{
}
