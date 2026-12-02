using Squid.Message.Enums;

namespace Squid.Message.Models.Authorization;

/// <summary>
/// Whether a caller holds one permission in a space and, when they do, the scope of every role that grants it (one entry per role;
/// <see cref="RoleScopeGrant.Unrestricted"/> alone for a system administrator). A denied permission carries the reason instead.
/// </summary>
public sealed record PermissionGrants(Permission Permission, IReadOnlyList<RoleScopeGrant> Grants, string DenialReason = null)
{
    /// <summary>The space the permission was evaluated in; null when the grants hold in every space (a system administrator, or system-wide roles only).</summary>
    public int? SpaceId { get; init; }

    public bool IsGranted => DenialReason == null;

    public static PermissionGrants Denied(Permission permission, string reason) => new(permission, [], reason);
}
