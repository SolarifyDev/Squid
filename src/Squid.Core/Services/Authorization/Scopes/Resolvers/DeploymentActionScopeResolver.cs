using Squid.Core.Persistence.Db;
using Squid.Core.Persistence.Entities.Deployments;
using Squid.Message.Enums;
using Squid.Message.Models.Authorization;

namespace Squid.Core.Services.Authorization.Scopes.Resolvers;

public sealed class DeploymentActionScopeResolver(IRepository repository) : LocatingResourceScopeResolver
{
    public override ResourceKind Kind => ResourceKind.DeploymentAction;

    public override bool IsInsideAProject => true;

    // An action has no space of its own: it lives in its step's process's.
    public override async Task<IReadOnlyList<LocatedResource>> LocateAsync(IReadOnlyCollection<int> ids, CancellationToken ct)
    {
        var idList = ids.ToList();

        var rows = await (from action in repository.QueryNoTracking<DeploymentAction>(a => idList.Contains(a.Id))
            join step in repository.QueryNoTracking<DeploymentStep>() on action.StepId equals step.Id
            join process in repository.QueryNoTracking<DeploymentProcess>() on step.ProcessId equals process.Id
            join project in repository.QueryNoTracking<Project>() on process.ProjectId equals project.Id into projects
            from project in projects.DefaultIfEmpty()
            select new { action.Id, process.SpaceId, process.ProjectId, ProjectGroupId = project == null ? 0 : project.ProjectGroupId }).TagWith(ResourceScopeQueryTags.Resolver).ToListAsync(ct).ConfigureAwait(false);

        return rows.Select(r => ScopePlacement.Locate(Kind, r.Id, r.SpaceId, ScopePlacement.Of(r.ProjectId, r.ProjectGroupId))).ToList();
    }
}
