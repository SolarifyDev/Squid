namespace Squid.Core.Services.Assistant.Identity.Exceptions;

/// <summary>The call names no real user (id zero or below): never read as the internal user, nothing ran.</summary>
public sealed class AssistantUserIdInvalidException(int userId) : InvalidOperationException($"Assistant calls run as a user, and {userId} is not a user id")
{
    public int UserId { get; } = userId;
}
