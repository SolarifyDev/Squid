namespace Squid.Core.Services.Account.ApiKeys.Exceptions;

/// <summary>A key may be created for oneself or for a service account, never for another person: it would let the creator act as them. Mapped to 403.</summary>
public sealed class ApiKeyForAnotherPersonException(int userId) : InvalidOperationException($"User {userId} is a person, not a service account: only they can create their own API keys")
{
    public int UserId { get; } = userId;
}
