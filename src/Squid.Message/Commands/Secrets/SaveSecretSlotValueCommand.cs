using Squid.Message.Attributes;
using Squid.Message.Enums;
using Squid.Message.Models.Secrets;
using Squid.Message.Response;

namespace Squid.Message.Commands.Secrets;

/// <summary>
/// The person who owns a secret slot enters its value, which is stored encrypted and never answered back. Only a person may send it: an AI
/// agent's key and the MCP endpoint are refused, so a value never passes through a model. Entering it again before a plan used it replaces it.
/// </summary>
[MessageSummary("Enter the value of a secret slot you own (stored encrypted, never shown).")]
[ChangeRisk(ChangeRisk.Low)]
[HumanOnly]
public class SaveSecretSlotValueCommand : ICommand
{
    /// <summary>The longest value a slot takes, in characters (a private key or a kubeconfig fits).</summary>
    public const int MaxValueLength = 65536;

    public string SlotId { get; set; }

    [SecretField]
    public string Value { get; set; }
}

public class SaveSecretSlotValueResponse : SquidResponse<SecretSlotDto>
{
}
