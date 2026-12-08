namespace Squid.Core.Services.Secrets.Exceptions;

/// <summary>The secret slot can no longer take a value: it expired, or a plan already used it. The agent asks for a new one.</summary>
public sealed class SecretSlotClosedException(string slotId) : InvalidOperationException("This secret slot expired or was already used; ask the agent to request the secret again")
{
    public const string ErrorKind = "SecretSlotClosed";

    public string SlotId { get; } = slotId;
}
