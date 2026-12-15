namespace Squid.Core.Services.Assistant.Identity.Exceptions;

/// <summary>The user is a service or system account (the internal user included): none of them signs in, so the assistant never acts as one.</summary>
public sealed class AssistantUserNotAPersonException(int userId) : InvalidOperationException($"User {userId} is a service or system account, and the assistant acts only as a person who signs in")
{
    public int UserId { get; } = userId;
}
