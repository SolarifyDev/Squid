namespace Squid.Core.Services.Secrets.Exceptions;

/// <summary>The value of a reveal slot was already shown, or the slot expired: it is never shown again. What it held must be made anew (a new API key).</summary>
public sealed class SecretRevealClosedException(string slotId) : InvalidOperationException("This value was already shown once, or its time to be viewed ran out; it cannot be shown again")
{
    public const string ErrorKind = "SecretRevealClosed";

    public string SlotId { get; } = slotId;
}
