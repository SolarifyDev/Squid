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
    /// For writes whose contract keeps ids that match nothing (agent registration): throws <see cref="ReferencesOutsideSpaceException"/>
    /// listing every id of <paramref name="kind"/> that is a resource of another space than <paramref name="spaceId"/>; ids that match
    /// nothing, and resources of no space, are accepted.
    /// </summary>
    Task EnsureNoneOfAnotherSpaceAsync(int spaceId, ResourceKind kind, IEnumerable<int> ids, CancellationToken ct);
}

public sealed class SpaceReferenceValidator(IResourceScopeResolverRegistry resolvers) : ISpaceReferenceValidator
{
    public async Task EnsureInSpaceAsync(int spaceId, ResourceKind kind, IEnumerable<int> ids, IEnumerable<int> storedIds, CancellationToken ct)
    {
        if (spaceId <= 0) return;

        var added = AddedIds(ids, storedIds);

        if (added.Count == 0) return;

        var outside = await OutsideSpaceAsync(spaceId, kind, added, ct).ConfigureAwait(false);

        if (outside.Count > 0)
            throw new ReferencesOutsideSpaceException(spaceId, kind, outside);
    }

    public async Task EnsureNoneOfAnotherSpaceAsync(int spaceId, ResourceKind kind, IEnumerable<int> ids, CancellationToken ct)
    {
        var distinct = (ids ?? []).Distinct().ToList();

        if (spaceId <= 0 || distinct.Count == 0) return;

        var located = await resolvers.Get(kind).LocateAsync(distinct, ct).ConfigureAwait(false);
        var foreign = located.Where(resource => resource.SpaceId != null && resource.SpaceId != spaceId).Select(resource => resource.Id).OrderBy(id => id).ToList();

        if (foreign.Count > 0)
            throw new ReferencesOutsideSpaceException(spaceId, kind, foreign);
    }

    private static List<int> AddedIds(IEnumerable<int> ids, IEnumerable<int> storedIds) => (ids ?? []).Distinct().Except(storedIds ?? []).ToList();

    private async Task<List<int>> OutsideSpaceAsync(int spaceId, ResourceKind kind, List<int> ids, CancellationToken ct)
    {
        var located = await resolvers.Get(kind).LocateAsync(ids, ct).ConfigureAwait(false);

        var accepted = located.Where(resource => resource.SpaceId == null || resource.SpaceId == spaceId).Select(resource => resource.Id).ToHashSet();

        return ids.Where(id => !accepted.Contains(id)).OrderBy(id => id).ToList();
    }
}
