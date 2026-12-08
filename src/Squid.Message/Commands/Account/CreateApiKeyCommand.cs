using Squid.Message.Response;
using Squid.Message.Attributes;
using Squid.Message.Enums;

namespace Squid.Message.Commands.Account;

[MessageSummary("Create an API key for the signed-in user.")]
[ChangeRisk(ChangeRisk.High)]
public class CreateApiKeyCommand : ICommand, IApiKeyLifetime
{
    public string Description { get; set; }

    /// <summary>When the key stops working. Leave this and <see cref="ExpiresInDays"/> empty for a key that never expires; set at most one of them.</summary>
    public DateTimeOffset? ExpiresAt { get; set; }

    /// <summary>Days from now until the key stops working. Leave this and <see cref="ExpiresAt"/> empty for a key that never expires; set at most one of them.</summary>
    public int? ExpiresInDays { get; set; }
}

public class CreateApiKeyResponse : SquidResponse<CreateApiKeyResponseData>
{
}

public class CreateApiKeyResponseData
{
    public int Id { get; set; }
    [SecretField] public string ApiKey { get; set; }
    public string Description { get; set; }
}
