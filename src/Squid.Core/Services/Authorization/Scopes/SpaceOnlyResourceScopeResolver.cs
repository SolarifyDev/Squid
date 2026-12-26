using Squid.Core.Services.Authorization.Scopes.Resolvers;
using Squid.Message.Models.Authorization;

namespace Squid.Core.Services.Authorization.Scopes;

/// <summary>
/// A resolver for a kind that belongs to a space but sits in no project, project group or environment: it reads only each resource's space
/// (a space of zero or less, or none, marks a resource shared by every space), so a role's project or environment scope never restricts it.
/// </summary>
public abstract class SpaceOnlyResourceScopeResolver : LocatingResourceScopeResolver
{
    public sealed override bool IsInsideAProject => false;

    public override async Task<IReadOnlyList<LocatedResource>> LocateAsync(IReadOnlyCollection<int> ids, CancellationToken ct)
    {
        var owners = await ReadSpacesAsync(ids.ToList(), ct).ConfigureAwait(false);

        return owners.Select(owner => ScopePlacement.Locate(Kind, owner.Id, owner.SpaceId) with { SpaceIsFixed = owner.SpaceIsFixed }).ToList();
    }

    protected abstract Task<List<SpaceOwner>> ReadSpacesAsync(List<int> ids, CancellationToken ct);

    /// <summary>The space one resource belongs to, and whether it can change after the resource was created (see <see cref="LocatedResource.SpaceIsFixed"/>).</summary>
    protected sealed record SpaceOwner(int Id, int? SpaceId, bool SpaceIsFixed = true);
}
