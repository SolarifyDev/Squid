namespace Squid.Core.Services.Account.ApiKeys.Exceptions;

/// <summary>System users' keys (e.g. the install bootstrap keys) are issued by the system itself, never through the key endpoints. Mapped to 403.</summary>
public sealed class ApiKeyForSystemUserException(int userId) : InvalidOperationException($"User {userId} is a system user: its API keys are issued by the system")
{
    public int UserId { get; } = userId;
}
