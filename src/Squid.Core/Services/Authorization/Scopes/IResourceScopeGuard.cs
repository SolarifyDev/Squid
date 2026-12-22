using Squid.Message.Models.Authorization;

namespace Squid.Core.Services.Authorization.Scopes;

/// <summary>
/// Checks resources a message only discovers while it runs (a project found by name or package, a default project group) against the
/// permissions of the message being handled, with the grants its authorization already loaded. Throws the usual permission-denied
/// exception when a target is out of the caller's scope; does nothing for internal callers, unrestricted callers or outside a message.
/// Call it before the first write so a refusal leaves nothing behind.
/// </summary>
public interface IResourceScopeGuard : IScopedDependency
{
    Task EnsureAsync(IReadOnlyCollection<ResourceScopeTarget> targets, CancellationToken ct);

    /// <summary>
    /// As <see cref="EnsureAsync(IReadOnlyCollection{ResourceScopeTarget}, CancellationToken)"/> for targets that belong to <paramref name="spaceId"/>: a target in a
    /// space other than the one the message was authorized in is refused as not found.
    /// </summary>
    Task EnsureAsync(int spaceId, IReadOnlyCollection<ResourceScopeTarget> targets, CancellationToken ct);
}
