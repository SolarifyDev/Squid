using Squid.Core.Services.Authorization.Exceptions;
using Squid.Message.Enums;
using Squid.Message.Models.Authorization;

namespace Squid.Core.Services.Authorization;

/// <summary>
/// A permission is evaluated in the space the message's resources belong to, not only in the space the message names. All of a message's
/// resources must share one space; the caller must hold the permission there and, when the message names a space, in that space too (it is
/// where the message writes). A refusal answers what the same message would get if the resources did not exist, so it reveals nothing about
/// a space the caller holds no permission in. A system administrator holds every permission everywhere and is not looked at here; a message
/// whose resources are not found, belong to no space, or that declares none is evaluated in the space it names, as before — except that a
/// message changing a system resource (one of no space whose kind is shared by every space, such as a system team) needs its permissions at
/// system level, from a role assigned without a space. Reading a system resource is evaluated as before.
/// </summary>
public partial class AuthorizationService
{
    private async Task<IReadOnlyList<PermissionGrants>> GrantsInResourceSpaceAsync(CallerRoles caller, MessageAuthorizationRequest request, CancellationToken ct)
    {
        var named = GrantsIn(caller, request.Permissions, request.SpaceId);

        if (!NeedsResourceSpace(caller, request)) return named;

        var spaces = await request.ResolveSpaces(ct).ConfigureAwait(false);

        if (spaces.IncludesSystem && request.ChangesResources) return GrantsAtSystemLevel(caller, request.Permissions);

        if (spaces.SpaceIds.Count == 0) return named;

        if (spaces.SpaceIds.Count > 1)
            throw RefusalAsMissing(named, new ResourcesInSeveralSpacesException(spaces.SpaceIds));

        return GrantsInSpace(caller, request, named, spaces.SpaceIds.Single());
    }

    // A system resource belongs to every space, so a role bound to one space never covers changing it: only a role assigned without a space does.
    private static IReadOnlyList<PermissionGrants> GrantsAtSystemLevel(CallerRoles caller, IReadOnlyList<Permission> permissions)
    {
        var atSystemLevel = GrantsIn(caller, permissions, null);
        var denied = atSystemLevel.FirstOrDefault(grants => !grants.IsGranted);

        if (denied != null)
            throw new SystemResourceChangeDeniedException(denied.Permission);

        return atSystemLevel;
    }

    // Looking at the resources only matters for a caller who holds every permission somewhere and is not a system administrator.
    private static bool NeedsResourceSpace(CallerRoles caller, MessageAuthorizationRequest request) => request.ResolveSpaces != null && !HasAdministerSystem(caller) && request.Permissions.All(permission => HoldsAnywhere(caller, permission));

    private static IReadOnlyList<PermissionGrants> GrantsInSpace(CallerRoles caller, MessageAuthorizationRequest request, IReadOnlyList<PermissionGrants> named, int resourceSpaceId)
    {
        if (resourceSpaceId == request.SpaceId) return named;

        var inResourceSpace = GrantsIn(caller, request.Permissions, resourceSpaceId);

        if (inResourceSpace.Any(grants => !grants.IsGranted) || (request.SpaceId != null && named.Any(grants => !grants.IsGranted)))
            throw RefusalAsMissing(named, new ResourceInUngrantedSpaceException(resourceSpaceId, request.SpaceId));

        return inResourceSpace;
    }

    // The message's own space refusing it, exactly as for an id that matches nothing; when that space grants it, the generic not-found.
    private static Exception RefusalAsMissing(IReadOnlyList<PermissionGrants> named, ResourceNotFoundException notFound)
    {
        var denied = named.FirstOrDefault(grants => !grants.IsGranted);

        return denied == null ? notFound : new PermissionDeniedException(denied.Permission, denied.DenialReason);
    }
}
