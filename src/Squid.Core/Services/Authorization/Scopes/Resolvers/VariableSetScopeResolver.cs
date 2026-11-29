using Squid.Core.Persistence.Db;
using Squid.Core.Persistence.Entities.Deployments;
using Squid.Message.Enums;
using Squid.Message.Models.Authorization;

namespace Squid.Core.Services.Authorization.Scopes.Resolvers;

public sealed class VariableSetScopeResolver(IRepository repository) : IResourceScopeResolver
{
    public ResourceKind Kind => ResourceKind.VariableSet;

    // A project's set sits in its project, an environment's set in its environment; a library set is shared across the space.
    public async Task<IReadOnlyList<ResourceScopeTarget>> ResolveAsync(IReadOnlyCollection<int> ids, CancellationToken ct)
    {
        var idList = ids.ToList();

        var owners = await repository.QueryNoTracking<VariableSet>(v => idList.Contains(v.Id)).Select(v => new { v.OwnerType, v.OwnerId }).TagWith(ResourceScopeQueryTags.Resolver).ToListAsync(ct).ConfigureAwait(false);

        var projectTargets = await ResolveProjectOwnersAsync(owners.Where(o => o.OwnerType == VariableSetOwnerType.Project).Select(o => o.OwnerId).ToList(), ct).ConfigureAwait(false);
        var environmentTargets = owners.Where(o => o.OwnerType == VariableSetOwnerType.Environment).Select(o => ScopePlacement.OfEnvironment(o.OwnerId));

        return projectTargets.Concat(environmentTargets).Distinct().ToList();
    }

    private async Task<List<ResourceScopeTarget>> ResolveProjectOwnersAsync(List<int> projectIds, CancellationToken ct)
    {
        if (projectIds.Count == 0) return [];

        var rows = await repository.QueryNoTracking<Project>(p => projectIds.Contains(p.Id)).Select(p => new { p.Id, p.ProjectGroupId }).TagWith(ResourceScopeQueryTags.Resolver).ToListAsync(ct).ConfigureAwait(false);

        return rows.Select(r => ScopePlacement.Of(r.Id, r.ProjectGroupId)).ToList();
    }
}
