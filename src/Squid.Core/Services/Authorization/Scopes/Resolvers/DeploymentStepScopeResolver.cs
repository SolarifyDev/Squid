using Squid.Core.Persistence.Db;
using Squid.Core.Persistence.Entities.Deployments;
using Squid.Message.Enums;
using Squid.Message.Models.Authorization;

namespace Squid.Core.Services.Authorization.Scopes.Resolvers;

public sealed class DeploymentStepScopeResolver(IRepository repository) : IResourceScopeResolver
{
    public ResourceKind Kind => ResourceKind.DeploymentStep;

    public async Task<IReadOnlyList<ResourceScopeTarget>> ResolveAsync(IReadOnlyCollection<int> ids, CancellationToken ct)
    {
        var idList = ids.ToList();

        var rows = await (from step in repository.QueryNoTracking<DeploymentStep>(s => idList.Contains(s.Id))
            join process in repository.QueryNoTracking<DeploymentProcess>() on step.ProcessId equals process.Id
            join project in repository.QueryNoTracking<Project>() on process.ProjectId equals project.Id
            select new { project.Id, project.ProjectGroupId }).TagWith(ResourceScopeQueryTags.Resolver).ToListAsync(ct).ConfigureAwait(false);

        return rows.Select(r => ScopePlacement.Of(r.Id, r.ProjectGroupId)).Distinct().ToList();
    }
}
