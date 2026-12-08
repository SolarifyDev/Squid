using Squid.Message.Attributes;
using Squid.Message.Models.Secrets;
using Squid.Message.Response;

namespace Squid.Message.Requests.Secrets;

/// <summary>
/// A secret slot's label, purpose and state, for the person who owns it (the page they enter it on). Never its value; anyone else is answered not
/// found.
/// </summary>
[MessageSummary("Get a secret slot's label, purpose and state (never its value).")]
public class GetSecretSlotRequest : IRequest
{
    public string SlotId { get; set; }
}

public class GetSecretSlotResponse : SquidResponse<SecretSlotDto>
{
}
