using Squid.Core.Services.Authorization.Scopes;
using Squid.Core.Services.Spaces.Exceptions;
using Squid.Message.Enums;

namespace Squid.Core.Services.Spaces;

/// <summary>
/// A resource of a space may reference only resources of that same space. Each write of such a reference calls this with the ids it is about
/// to store and the ids already stored on the record: only the ids it newly adds are looked up, so a record saved before this rule existed
/// keeps saving while it does not add a bad reference. A record of no space (space zero or less) is not checked, and a referenced resource
/// of no space is shared by every space, so both are accepted.
/// </summary>
public interface ISpaceReferenceValidator : IScopedDependency
{
    /// <summary>Throws <see cref="ReferencesOutsideSpaceException"/> listing every newly added id of <paramref name="kind"/> that is not a resource of <paramref name="spaceId"/>.</summary>
    Task EnsureInSpaceAsync(int spaceId, ResourceKind kind, IEnumerable<int> ids, IEnumerable<int> storedIds, CancellationToken ct);

    /// <summary>
    /// As <see cref="EnsureInSpaceAsync"/>, but refuses only newly added ids that exist in another space: an id that matches nothing is
    /// accepted. For writes made by agents and scripts in the field, which have always stored such ids and must keep doing so.
    /// </summary>
    Task EnsureNoneInOtherSpaceAsync(int spaceId, ResourceKind kind, IEnumerable<int> ids, IEnumerable<int> storedIds, CancellationToken ct);
}

public sealed class SpaceReferenceValidator(IResourceScopeResolverRegistry resolvers) : ISpaceReferenceValidator
{
    public Task EnsureInSpaceAsync(int spaceId, ResourceKind kind, IEnumerable<int> ids, IEnumerable<int> storedIds, CancellationToken ct) => EnsureAddedInSpaceAsync(spaceId, kind, AddedIds(ids, storedIds), false, ct);

    public Task EnsureNoneInOtherSpaceAsync(int spaceId, ResourceKind kind, IEnumerable<int> ids, IEnumerable<int> storedIds, CancellationToken ct) => EnsureAddedInSpaceAsync(spaceId, kind, AddedIds(ids, storedIds), true, ct);

    private async Task EnsureAddedInSpaceAsync(int spaceId, ResourceKind kind, List<int> added, bool acceptMissing, CancellationToken ct)
    {
        if (spaceId <= 0 || added.Count == 0) return;

        var outside = await OutsideSpaceAsync(spaceId, kind, added, acceptMissing, ct).ConfigureAwait(false);

        if (outside.Count > 0)
            throw new ReferencesOutsideSpaceException(spaceId, kind, outside);
    }

    private static List<int> AddedIds(IEnumerable<int> ids, IEnumerable<int> storedIds) => (ids ?? []).Distinct().Except(storedIds ?? []).ToList();

    private async Task<List<int>> OutsideSpaceAsync(int spaceId, ResourceKind kind, List<int> ids, bool acceptMissing, CancellationToken ct)
    {
        var located = await resolvers.Get(kind).LocateAsync(ids, ct).ConfigureAwait(false);

        var accepted = located.Where(resource => resource.SpaceId == null || resource.SpaceId == spaceId).Select(resource => resource.Id).ToHashSet();

        if (acceptMissing) accepted.UnionWith(ids.Except(located.Select(resource => resource.Id)));

        return ids.Where(id => !accepted.Contains(id)).OrderBy(id => id).ToList();
    }
}
