using Squid.Message.Enums;

namespace Squid.Message.Models.Authorization;

/// <summary>
/// One resource a message acts on, as found in the database: the space it belongs to (null for a resource of no space, such as a server task
/// that is not bound to one) and where it sits for role scopes (none for a resource no scope restricts, such as a library variable set).
/// </summary>
public sealed record LocatedResource(ResourceKind Kind, int Id, int? SpaceId, IReadOnlyList<ResourceScopeTarget> Targets)
{
    /// <summary>
    /// False when the space was derived from data that can change after the resource was created (a team of no space is placed in the space
    /// it owns while it holds no system-level role), so it must be read again for every message and never remembered across requests.
    /// </summary>
    public bool SpaceIsFixed { get; init; } = true;
}
