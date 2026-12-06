using Squid.Message.Response;
using Squid.Message.Attributes;
using Squid.Message.Enums;

namespace Squid.Message.Commands.Account;

[MessageSummary("Revoke one of the signed-in user's API keys.")]
[ChangeRisk(ChangeRisk.High)]
public class DeleteApiKeyCommand : ICommand
{
    public int ApiKeyId { get; set; }
}

public class DeleteApiKeyResponse : SquidResponse
{
}
