using Squid.Core.Persistence.Db;
using Squid.Core.Persistence.Entities.Deployments;

namespace Squid.Core.Services.Deployments.LifeCycle;

internal static class DeploymentHistoryCleanup
{
    internal static async Task DeleteOrphanedSnapshotsAsync(IRepository repository, List<Persistence.Entities.Deployments.Release> candidates, List<Deployment> deployments, CancellationToken cancellationToken)
    {
        var processIds = deployments.Select(d => d.ProcessSnapshotId ?? 0).Concat(candidates.Select(r => r.ProjectDeploymentProcessSnapshotId)).Where(id => id > 0).Distinct().ToList();
        var variableIds = deployments.Select(d => d.VariableSetSnapshotId ?? 0).Concat(candidates.Select(r => r.ProjectVariableSetSnapshotId)).Where(id => id > 0).Distinct().ToList();
        var releases = repository.QueryNoTracking<Persistence.Entities.Deployments.Release>();
        var remaining = repository.QueryNoTracking<Deployment>();
        if (processIds.Count > 0)
            await repository.ExecuteDeleteAsync<DeploymentProcessSnapshot>(s => processIds.Contains(s.Id)
                && !releases.Any(r => r.ProjectDeploymentProcessSnapshotId == s.Id)
                && !remaining.Any(d => d.ProcessSnapshotId == s.Id), cancellationToken).ConfigureAwait(false);
        if (variableIds.Count > 0)
            await repository.ExecuteDeleteAsync<VariableSetSnapshot>(s => variableIds.Contains(s.Id)
                && !releases.Any(r => r.ProjectVariableSetSnapshotId == s.Id)
                && !remaining.Any(d => d.VariableSetSnapshotId == s.Id), cancellationToken).ConfigureAwait(false);
    }

    // Audit pruning belongs exclusively to retention, never to manual deletion.
    internal static async Task DeleteTasksAsync(IRepository repository, List<int> taskIds, CancellationToken cancellationToken)
    {
        await repository.ExecuteDeleteAsync<ServerTaskLog>(l => taskIds.Contains(l.ServerTaskId), cancellationToken).ConfigureAwait(false);
        await repository.ExecuteDeleteAsync<DeploymentInterruption>(i => taskIds.Contains(i.ServerTaskId), cancellationToken).ConfigureAwait(false);
        await repository.ExecuteDeleteAsync<DeploymentExecutionCheckpoint>(c => taskIds.Contains(c.ServerTaskId), cancellationToken).ConfigureAwait(false);
        await repository.ExecuteDeleteAsync<Persistence.Entities.Deployments.ActivityLog>(a => taskIds.Contains(a.ServerTaskId), cancellationToken).ConfigureAwait(false);
        await repository.ExecuteDeleteAsync<Persistence.Entities.Deployments.ServerTask>(t => taskIds.Contains(t.Id), cancellationToken).ConfigureAwait(false);
    }
}
