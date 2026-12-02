using Squid.Core.Services.Common.Exceptions;

namespace Squid.Core.Services.Account.Exceptions;

/// <summary>Thrown when a user account does not exist. An <see cref="InvalidOperationException"/> with the message legacy routes always answered; canonical routes answer 404.</summary>
public sealed class UserNotFoundException(int userId) : InvalidOperationException($"User {userId} not found"), IResourceNotFoundException
{
    public int UserId { get; } = userId;
}
