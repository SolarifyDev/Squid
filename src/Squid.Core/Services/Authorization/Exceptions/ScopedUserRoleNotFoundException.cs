using Squid.Core.Services.Common.Exceptions;

namespace Squid.Core.Services.Authorization.Exceptions;

/// <summary>Thrown when a team's role assignment does not exist. An <see cref="InvalidOperationException"/> with the message legacy routes always answered; canonical routes answer 404.</summary>
public sealed class ScopedUserRoleNotFoundException(int scopedUserRoleId) : InvalidOperationException($"Scoped user role {scopedUserRoleId} not found"), IResourceNotFoundException
{
    public int ScopedUserRoleId { get; } = scopedUserRoleId;
}
