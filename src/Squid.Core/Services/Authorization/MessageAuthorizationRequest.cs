using Squid.Message.Enums;
using Squid.Message.Models.Authorization;

namespace Squid.Core.Services.Authorization;

/// <summary>
/// One message's authorization: the caller, the space, every permission the message requires, and how to find the resources it acts on.
/// The targets are resolved only when some granting role is restricted, so unrestricted callers never pay for the lookup.
/// </summary>
public sealed record MessageAuthorizationRequest(int UserId, int? SpaceId, IReadOnlyList<Permission> Permissions, Func<CancellationToken, Task<IReadOnlyList<ResourceScopeTarget>>> ResolveTargets)
{
    /// <summary>
    /// The spaces the message's resources belong to, which decide where its permissions are evaluated. Null only for a request that acts on
    /// no resource of its own; then the permissions are evaluated in <see cref="SpaceId"/> alone.
    /// </summary>
    public Func<CancellationToken, Task<ResourceSpaces>> ResolveSpaces { get; init; }

    /// <summary>
    /// True for a message that changes what it acts on (a command), false for one that only reads it (a request): changing a system resource
    /// needs the permissions at system level, reading it does not.
    /// </summary>
    public bool ChangesResources { get; init; }

    /// <summary>True when what every member may see of an open project does not include what the message answers.</summary>
    public bool ThroughRolesOnly { get; init; }

    /// <summary>True for a message that acts on every project of the space, private ones included, without naming them.</summary>
    public bool ActsOnEveryProject { get; init; }

    /// <summary>What <see cref="ResolveTargets"/> would answer if nothing of these projects existed. Null only for a request that acts on no resource of its own.</summary>
    public Func<IReadOnlySet<int>, CancellationToken, Task<IReadOnlyList<ResourceScopeTarget>>> ResolveTargetsWithout { get; init; }

    /// <summary>Whether the message names something of a project that does not exist. Null only for a request that acts on no resource of its own.</summary>
    public Func<CancellationToken, Task<bool>> NamesMissing { get; init; }
}
