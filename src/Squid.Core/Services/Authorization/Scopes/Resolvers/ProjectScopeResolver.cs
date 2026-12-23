using Squid.Core.Persistence.Db;
using Squid.Core.Persistence.Entities.Deployments;
using Squid.Message.Enums;
using Squid.Message.Models.Authorization;

namespace Squid.Core.Services.Authorization.Scopes.Resolvers;

public sealed class ProjectScopeResolver(IRepository repository) : LocatingResourceScopeResolver, IDeletedResourceLocator
{
    public override ResourceKind Kind => ResourceKind.Project;

    public override bool IsInsideAProject => true;

    public override async Task<IReadOnlyList<LocatedResource>> LocateAsync(IReadOnlyCollection<int> ids, CancellationToken ct)
    {
        var idList = ids.ToList();

        var rows = await repository.QueryNoTracking<Project>(p => idList.Contains(p.Id)).Select(p => new { p.Id, p.SpaceId, p.ProjectGroupId }).TagWith(ResourceScopeQueryTags.Resolver).ToListAsync(ct).ConfigureAwait(false);

        return rows.Select(r => ScopePlacement.Locate(Kind, r.Id, r.SpaceId, ScopePlacement.Of(r.Id, r.ProjectGroupId))).ToList();
    }

    // Records left in two spaces place the project in both, so a message naming it is refused. Never remembered: the space cache holds one space for an id.
    public async Task<IReadOnlyList<LocatedResource>> LocateDeletedAsync(IReadOnlyCollection<int> ids, CancellationToken ct)
    {
        var idList = ids.ToList();

        var left = await repository.QueryNoTracking<DeploymentProcess>(p => idList.Contains(p.ProjectId)).Select(p => new { p.ProjectId, p.SpaceId })
            .Union(repository.QueryNoTracking<VariableSet>(v => v.OwnerType == VariableSetOwnerType.Project && idList.Contains(v.OwnerId)).Select(v => new { ProjectId = v.OwnerId, v.SpaceId }))
            .Union(repository.QueryNoTracking<Channel>(c => idList.Contains(c.ProjectId)).Select(c => new { c.ProjectId, c.SpaceId }))
            .Union(repository.QueryNoTracking<Release>(r => idList.Contains(r.ProjectId)).Select(r => new { r.ProjectId, r.SpaceId }))
            .Union(repository.QueryNoTracking<Deployment>(d => idList.Contains(d.ProjectId)).Select(d => new { d.ProjectId, d.SpaceId }))
            .TagWith(ResourceScopeQueryTags.Resolver).ToListAsync(ct).ConfigureAwait(false);

        return left.Select(r => ScopePlacement.Locate(Kind, r.ProjectId, r.SpaceId, ScopePlacement.Of(r.ProjectId, 0)) with { SpaceIsFixed = false }).ToList();
    }
}
