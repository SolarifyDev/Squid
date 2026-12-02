using Squid.Core.Services.Common.Exceptions;

namespace Squid.Core.Services.Authorization.Exceptions;

/// <summary>Thrown when a user role does not exist. An <see cref="InvalidOperationException"/> with the message legacy routes always answered; canonical routes answer 404.</summary>
public sealed class UserRoleNotFoundException(int userRoleId) : InvalidOperationException($"User role {userRoleId} not found"), IResourceNotFoundException
{
    public int UserRoleId { get; } = userRoleId;
}
