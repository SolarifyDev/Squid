namespace Squid.Core.Services.Assistant.Identity.Exceptions;

/// <summary>The user is disabled: the assistant does not act as someone who cannot sign in.</summary>
public sealed class AssistantUserDisabledException(int userId) : InvalidOperationException($"User {userId} is disabled, so the assistant cannot act as them")
{
    public int UserId { get; } = userId;
}
