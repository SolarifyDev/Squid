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

    Task<IReadOnlyList<ResourceScopeTarget>> ResolveAsync(IReadOnlyCollection<int> ids, CancellationToken ct);

    /// <summary>Every resource found, each with its own space and placements, read in the same single query; missing ids are left out.</summary>
    Task<IReadOnlyList<LocatedResource>> LocateAsync(IReadOnlyCollection<int> ids, CancellationToken ct);
}
