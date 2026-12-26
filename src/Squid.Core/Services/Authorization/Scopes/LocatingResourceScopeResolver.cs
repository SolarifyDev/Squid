using Squid.Message.Enums;
using Squid.Message.Models.Authorization;

namespace Squid.Core.Services.Authorization.Scopes;

/// <summary>A resolver whose targets are the placements of the resources it locates, so the two can never disagree.</summary>
public abstract class LocatingResourceScopeResolver : IResourceScopeResolver
{
    public abstract ResourceKind Kind { get; }

    public virtual bool IsSystemWhenSpaceless => false;

    public abstract bool IsInsideAProject { get; }

    public abstract Task<IReadOnlyList<LocatedResource>> LocateAsync(IReadOnlyCollection<int> ids, CancellationToken ct);

    public async Task<IReadOnlyList<ResourceScopeTarget>> ResolveAsync(IReadOnlyCollection<int> ids, CancellationToken ct)
    {
        var located = await LocateAsync(ids, ct).ConfigureAwait(false);

        return located.SelectMany(resource => resource.Targets).Distinct().ToList();
    }
}
