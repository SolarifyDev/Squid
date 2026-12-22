using Squid.Message.Attributes;
using Squid.Message.Enums;
using Squid.Message.Models.Secrets;
using Squid.Message.Response;

namespace Squid.Message.Commands.Secrets;

/// <summary>
/// The person who owns a reveal slot views the value the server kept for them (a new API key their AI agent created), once: the value is cleared
/// as it is answered, and a second reveal is refused. Only a person signed in interactively may send it, never an AI agent nor any API key, so
/// the value never passes through a model.
/// </summary>
[MessageSummary("View, once, a value Squid kept for you on a reveal secret slot you own.")]
[ChangeRisk(ChangeRisk.Low)]
[HumanOnly]
[InteractiveSessionOnly]
public class RevealSecretSlotValueCommand : ICommand
{
    public string SlotId { get; set; }
}

public class RevealSecretSlotValueResponse : SquidResponse<RevealedSecretDto>
{
}
