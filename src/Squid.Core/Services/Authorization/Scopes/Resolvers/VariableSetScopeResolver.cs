using Squid.Core.Persistence.Db;
using Squid.Core.Persistence.Entities.Deployments;
using Squid.Message.Enums;
using Squid.Message.Models.Authorization;

namespace Squid.Core.Services.Authorization.Scopes.Resolvers;

public sealed class VariableSetScopeResolver(IRepository repository) : LocatingResourceScopeResolver
{
    public override ResourceKind Kind => ResourceKind.VariableSet;

    // A project's set sits in its project, an environment's set in its environment; a library set is shared across the space.
    public override async Task<IReadOnlyList<LocatedResource>> LocateAsync(IReadOnlyCollection<int> ids, CancellationToken ct)
    {
        var idList = ids.ToList();

        var rows = await (from set in repository.QueryNoTracking<VariableSet>(v => idList.Contains(v.Id) && v.OwnerType != VariableSetOwnerType.Runbook)
            join project in repository.QueryNoTracking<Project>() on set.OwnerId equals project.Id into projects
            from project in projects.DefaultIfEmpty()
            select new { set.Id, set.SpaceId, set.OwnerType, set.OwnerId, ProjectGroupId = project == null ? (int?)null : project.ProjectGroupId }).TagWith(ResourceScopeQueryTags.Resolver).ToListAsync(ct).ConfigureAwait(false);

        return rows.Select(r => ScopePlacement.Locate(Kind, r.Id, r.SpaceId, OwnerPlacement(r.OwnerType, r.OwnerId, r.ProjectGroupId))).ToList();
    }

    private static ResourceScopeTarget[] OwnerPlacement(VariableSetOwnerType ownerType, int ownerId, int? projectGroupId) => ownerType switch
    {
        VariableSetOwnerType.Project when projectGroupId.HasValue => [ScopePlacement.Of(ownerId, projectGroupId.Value)],
        VariableSetOwnerType.Environment => [ScopePlacement.OfEnvironment(ownerId)],
        _ => []
    };
}
