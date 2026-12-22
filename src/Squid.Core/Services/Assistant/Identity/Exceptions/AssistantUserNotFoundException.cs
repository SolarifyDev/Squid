namespace Squid.Core.Services.Assistant.Identity.Exceptions;

/// <summary>No user has the id (never created, or deleted): nothing ran, and the call never falls back to the internal user.</summary>
public sealed class AssistantUserNotFoundException(int userId) : InvalidOperationException($"User {userId} does not exist, so the assistant cannot act as them")
{
    public int UserId { get; } = userId;
}
