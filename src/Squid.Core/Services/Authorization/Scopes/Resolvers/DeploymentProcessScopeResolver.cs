using Squid.Core.Persistence.Db;
using Squid.Core.Persistence.Entities.Deployments;
using Squid.Message.Enums;
using Squid.Message.Models.Authorization;

namespace Squid.Core.Services.Authorization.Scopes.Resolvers;

public sealed class DeploymentProcessScopeResolver(IRepository repository) : LocatingResourceScopeResolver
{
    public override ResourceKind Kind => ResourceKind.DeploymentProcess;

    public override async Task<IReadOnlyList<LocatedResource>> LocateAsync(IReadOnlyCollection<int> ids, CancellationToken ct)
    {
        var idList = ids.ToList();

        var rows = await (from process in repository.QueryNoTracking<DeploymentProcess>(x => idList.Contains(x.Id))
            join project in repository.QueryNoTracking<Project>() on process.ProjectId equals project.Id
            select new { process.Id, process.SpaceId, ProjectId = project.Id, project.ProjectGroupId }).TagWith(ResourceScopeQueryTags.Resolver).ToListAsync(ct).ConfigureAwait(false);

        return rows.Select(r => ScopePlacement.Locate(Kind, r.Id, r.SpaceId, ScopePlacement.Of(r.ProjectId, r.ProjectGroupId))).ToList();
    }
}
