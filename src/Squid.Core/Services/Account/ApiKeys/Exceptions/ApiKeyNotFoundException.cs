namespace Squid.Core.Services.Account.ApiKeys.Exceptions;

/// <summary>The key does not exist, is already revoked, or belongs to someone other than the user the request names. Mapped to 404.</summary>
public sealed class ApiKeyNotFoundException(int userId, int apiKeyId) : InvalidOperationException($"API key {apiKeyId} of user {userId} not found")
{
    public int UserId { get; } = userId;

    public int ApiKeyId { get; } = apiKeyId;
}
