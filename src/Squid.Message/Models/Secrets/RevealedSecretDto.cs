using Squid.Message.Attributes;

namespace Squid.Message.Models.Secrets;

/// <summary>A reveal slot as its owner sees it, now used, and its value: answered this once and never stored anywhere again.</summary>
public class RevealedSecretDto
{
    public SecretSlotDto Slot { get; set; }

    [SecretField]
    public string Value { get; set; }
}
