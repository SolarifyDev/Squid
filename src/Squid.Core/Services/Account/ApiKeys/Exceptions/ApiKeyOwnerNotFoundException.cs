namespace Squid.Core.Services.Account.ApiKeys.Exceptions;

/// <summary>The user whose keys the request is about does not exist. Mapped to 404.</summary>
public sealed class ApiKeyOwnerNotFoundException(int userId) : InvalidOperationException($"User {userId} not found")
{
    public int UserId { get; } = userId;
}
