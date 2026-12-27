namespace Squid.Core.Services.Identity.Acting;

/// <summary>Work cannot be done as the person who asked for it, or not any more: their account, their web sign-in or their API key no longer stands.</summary>
public sealed class ActingPersonLostException(string reason) : UnauthorizedAccessException($"This cannot be done as the person who asked for it: {reason}.")
{
    public string Reason { get; } = reason;
}
