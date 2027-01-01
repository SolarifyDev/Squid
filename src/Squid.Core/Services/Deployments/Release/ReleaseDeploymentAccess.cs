using Squid.Core.Services.OctopusImport.Octopus;
using Squid.Core.Services.OctopusImport.SourceMap;
using TaskState = Squid.Core.Services.Deployments.ServerTask.TaskState;
using TaskEntity = Squid.Core.Persistence.Entities.Deployments.ServerTask;
using Squid.Core.Persistence.Entities.Deployments;
using Squid.Core.Services.Deployments.DeploymentCompletions;
using System.Security.Cryptography;
using System.Text;
using Squid.Core.Persistence.Db;
using Squid.Core.Services.Authorization;
using Squid.Core.Services.Authorization.Scopes;
using Squid.Core.Services.Authorization.Scopes.Resolvers;
using Squid.Core.Services.Identity;
using Squid.Message.Enums;

namespace Squid.Core.Services.Deployments.Release;

public interface IReleaseDeploymentAccess : IScopedDependency
{
    Task<(bool CanView, bool CanDelete)> CheckAsync(int spaceId, int projectId, List<Deployment> deployments, CancellationToken ct);
    Task<string> DeletionBlockAsync(int spaceId, int projectId, int releaseId, List<Deployment> deployments, CancellationToken ct);
}

public sealed class ReleaseDeploymentAccess(IRepository repository, ICurrentUser currentUser, IAuthorizationService authorization,
    IProjectAccessReader projectAccess, IDeploymentCompletionDataProvider completions) : IReleaseDeploymentAccess
{
    public async Task<(bool CanView, bool CanDelete)> CheckAsync(int spaceId, int projectId, List<Deployment> deployments, CancellationToken ct)
    {
        if (deployments.Any(d => d.SpaceId != spaceId || d.ProjectId != projectId || d.EnvironmentId <= 0)) return (false, false);
        if (currentUser.IsInternal) return (true, true);
        if (currentUser.Id is not { } userId) return (false, false);

        // Deployment details require an explicit role, even on open projects.
        var caller = await authorization.LoadRoleGrantsAsync(userId, ct).ConfigureAwait(false);
        var grants = caller.Holds(spaceId, [Permission.ReleaseDelete, Permission.DeploymentView, Permission.DeploymentDelete]);
        var group = await repository.QueryNoTracking<Persistence.Entities.Deployments.Project>(p => p.Id == projectId && p.SpaceId == spaceId)
            .Select(p => (int?)p.ProjectGroupId).SingleOrDefaultAsync(ct).ConfigureAwait(false);
        if (!group.HasValue) return (false, false);

        var targets = deployments.Select(d => d.EnvironmentId).Distinct().DefaultIfEmpty().Select(id => ScopePlacement.Of(projectId, group.Value, id)).ToList();
        var access = await projectAccess.GetLevelsAsync(grants, targets, ct).ConfigureAwait(false);
        bool Covers(Permission permission) => grants.Any(g => g.Permission == permission && g.IsGranted && ResourceScopeRules.Covers(g.Grants, targets, access));

        var canDelete = Covers(Permission.ReleaseDelete);
        if (deployments.Count == 0) return (canDelete || Covers(Permission.DeploymentView), canDelete);
        var canView = Covers(Permission.DeploymentView);
        return (canView, canView && canDelete && Covers(Permission.DeploymentDelete));
    }

    // The confirmation preview and the locked delete use the same safety checks.
    public async Task<string> DeletionBlockAsync(int spaceId, int projectId, int releaseId, List<Deployment> deployments, CancellationToken ct)
    {
        var taskIds = deployments.Where(d => d.TaskId.HasValue).Select(d => d.TaskId.Value).Distinct().ToList();
        var tasks = await repository.QueryNoTracking<TaskEntity>(t => taskIds.Contains(t.Id))
            .Select(t => new { t.Id, t.State, t.SpaceId, t.ProjectId, t.EnvironmentId }).ToListAsync(ct).ConfigureAwait(false);
        var byId = tasks.ToDictionary(t => t.Id);
        if (deployments.Any(d => d.TaskId is not int id || !byId.TryGetValue(id, out var task) || task.SpaceId != spaceId
            || (task.ProjectId > 0 && task.ProjectId != projectId) || (task.EnvironmentId > 0 && task.EnvironmentId != d.EnvironmentId))
            || await repository.AnyAsync<RunbookRun>(r => taskIds.Contains(r.ServerTaskId), ct).ConfigureAwait(false)
            || await repository.AnyAsync<Deployment>(d => d.ReleaseId != releaseId && d.TaskId.HasValue && taskIds.Contains(d.TaskId.Value), ct).ConfigureAwait(false))
            return "Deployment tasks are missing, shared or outside this release's scope.";

        var active = tasks.FirstOrDefault(t => !TaskState.IsTerminal(t.State));
        if (active != null)
            return $"Deployment task {active.Id} is {active.State}. Wait for it to finish before deleting this release.";

        var successful = deployments.Where(d => byId[d.TaskId.Value].State == TaskState.Success).Select(d => d.Id).ToList();
        if (successful.Count > 0 && await repository.QueryNoTracking<DeploymentCompletion>(c => successful.Contains(c.DeploymentId) && c.State == TaskState.Success)
                .Select(c => c.DeploymentId).Distinct().CountAsync(ct).ConfigureAwait(false) != successful.Count)
            return "A successful deployment is missing its completion record. Verify the deployment history before deleting.";

        var current = await completions.GetCurrentlyDeployedReleaseIdsAsync(projectId, ct).ConfigureAwait(false);
        if (current.Contains(releaseId))
            return "This release is still in use. Deploy another version to each affected environment first.";

        var ids = deployments.Select(d => d.Id).ToList();
        var sourceMap = repository.QueryNoTracking<OctopusImportSourceMap>(m => m.SpaceId == spaceId);
        if (await OctopusImportSourceMapQueries.CreatedDestinationIds(sourceMap, OctopusResourceKind.Release).AnyAsync(id => id == releaseId, ct).ConfigureAwait(false)
            || await OctopusImportSourceMapQueries.CreatedDestinationIds(sourceMap, OctopusResourceKind.Deployment).AnyAsync(id => ids.Contains(id), ct).ConfigureAwait(false)
            || await OctopusImportSourceMapQueries.CreatedDestinationIds(sourceMap, OctopusResourceKind.ServerTask).AnyAsync(id => taskIds.Contains(id), ct).ConfigureAwait(false))
            return "Imported Octopus deployment history cannot be deleted.";

        return null;
    }

    // A confirmation identifies the exact set shown, including equal-count replacements.
    internal static string Version(int releaseId, IEnumerable<int> deploymentIds)
        => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes($"{releaseId}:{string.Join(",", deploymentIds.Order())}")));
}
