using Squid.Message.Enums;
using Squid.Message.Models.Authorization;

namespace Squid.Core.Services.Authorization.Scopes;

/// <summary>
/// Resolves the ids of one <see cref="ResourceKind"/> to where those resources sit (project with its group, project group, environment).
/// Returns one target per scoped placement of every resource found; ids that match nothing resolve to nothing, so the handler produces its
/// normal not-found answer instead of the authorization pipeline refusing a resource that does not exist.
/// </summary>
public interface IResourceScopeResolver : IScopedDependency
{
    ResourceKind Kind { get; }

    /// <summary>
    /// True when a resource of this kind that belongs to no space is a system resource, shared by every space (a system team), which only a
    /// caller holding the permission at system level may change; false when no space only means the resource is not bound to one.
    /// </summary>
    bool IsSystemWhenSpaceless { get; }

    /// <summary>True when a resource of this kind can sit in a project (or is one), so a private project hides it: to those it is hidden from it must be answered like one that does not exist.</summary>
    bool IsInsideAProject { get; }

    Task<IReadOnlyList<ResourceScopeTarget>> ResolveAsync(IReadOnlyCollection<int> ids, CancellationToken ct);

    /// <summary>
    /// Every resource found, each with its own space and placements, read in the same single query; missing ids are left out. What a deleted
    /// project left behind is found, still placed in that project but in no group, which is not known any more.
    /// </summary>
    Task<IReadOnlyList<LocatedResource>> LocateAsync(IReadOnlyCollection<int> ids, CancellationToken ct);
}
