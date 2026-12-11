using Squid.Message.Enums;
using Squid.Message.Models.Authorization;

namespace Squid.Core.Services.Authorization.Scopes;

/// <summary>
/// Which space each resource belongs to, remembered per server process. A resource's space is fixed when it is created and ids are never
/// reused, so a remembered fact never goes stale and needs no invalidation across pods. Only resources that were found are remembered: an id
/// that does not exist yet is looked up again next time. A resource whose space is not fixed (<see cref="LocatedResource.SpaceIsFixed"/>)
/// is never remembered, so it is looked up for every message.
/// </summary>
public interface IResourceSpaceCache : ISingletonDependency
{
    /// <summary>True when the space of the resource is known; <paramref name="spaceId"/> is then its space, or null for a resource of no space.</summary>
    bool TryGet(ResourceKind kind, int id, out int? spaceId);

    void Remember(IEnumerable<LocatedResource> resources);

    void Clear();
}
