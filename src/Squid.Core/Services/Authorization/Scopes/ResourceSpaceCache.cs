using System.Collections.Concurrent;
using Squid.Core.Settings.Authorization;
using Squid.Message.Enums;
using Squid.Message.Models.Authorization;

namespace Squid.Core.Services.Authorization.Scopes;

/// <summary>A bounded map of (kind, id) → space: once it holds its capacity it is emptied and fills again from the next lookups.</summary>
public sealed class ResourceSpaceCache(ResourceSpaceCacheSetting setting) : IResourceSpaceCache
{
    private readonly ConcurrentDictionary<(ResourceKind Kind, int Id), int?> _spaces = new();

    public int Count => _spaces.Count;

    public bool TryGet(ResourceKind kind, int id, out int? spaceId) => _spaces.TryGetValue((kind, id), out spaceId);

    public void Remember(IEnumerable<LocatedResource> resources)
    {
        foreach (var resource in resources.Where(resource => resource.SpaceIsFixed))
        {
            StartOverWhenFull();

            _spaces[(resource.Kind, resource.Id)] = resource.SpaceId;
        }
    }

    public void Clear() => _spaces.Clear();

    private void StartOverWhenFull()
    {
        if (_spaces.Count >= setting.EffectiveCapacity) _spaces.Clear();
    }
}
