using Squid.Core.Persistence.Db;
using Squid.Core.Persistence.Entities.Deployments;
using Squid.Core.Services.Deployments.DeploymentCompletions;
using Squid.Core.Services.Deployments.Deployments;
using Squid.Core.Services.Deployments.Project;
using Squid.Core.Services.Deployments.Release;
using Squid.Core.Services.Events;
using Squid.Core.Services.OctopusImport.Octopus;
using Squid.Core.Services.OctopusImport.SourceMap;
using Squid.Message.Enums.Deployments;
using TaskState = Squid.Core.Services.Deployments.ServerTask.TaskState;

namespace Squid.Core.Services.Deployments.LifeCycle;

public interface IRetentionPolicyEnforcer : IScopedDependency
{
    Task<int> EnforceRetentionForAllProjectsAsync(CancellationToken cancellationToken);

    Task EnforceRetentionForProjectAsync(int projectId, CancellationToken cancellationToken);
}

public class RetentionPolicyEnforcer(
    IProjectDataProvider projectDataProvider,
    ILifeCycleDataProvider lifeCycleDataProvider,
    IReleaseDataProvider releaseDataProvider,
    IDeploymentCompletionDataProvider deploymentCompletionDataProvider,
    IDeploymentDataProvider deploymentDataProvider,
    IEventService eventService,
    IRepository repository) : IRetentionPolicyEnforcer
{
    public async Task<int> EnforceRetentionForAllProjectsAsync(CancellationToken cancellationToken)
    {
        var projectIds = await repository.QueryNoTracking<Persistence.Entities.Deployments.Project>()
            .Where(p => !p.IsDisabled)
            .Select(p => p.Id)
            .ToListAsync(cancellationToken).ConfigureAwait(false);

        foreach (var projectId in projectIds)
        {
            try
            {
                await EnforceRetentionForProjectAsync(projectId, cancellationToken).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                Log.Error(ex, "Retention enforcement failed for project {ProjectId}", projectId);
            }
        }

        return projectIds.Count;
    }

    public async Task EnforceRetentionForProjectAsync(int projectId, CancellationToken cancellationToken)
    {
        var project = await projectDataProvider.GetProjectByIdAsync(projectId, cancellationToken).ConfigureAwait(false);
        
        if (project == null) return;

        var lifecycle = await lifeCycleDataProvider.GetLifecycleByIdAsync(project.LifecycleId, cancellationToken).ConfigureAwait(false);
        
        if (lifecycle == null) return;

        var phases = await lifeCycleDataProvider.GetPhasesByLifecycleIdAsync(lifecycle.Id, cancellationToken).ConfigureAwait(false);
        var phaseIds = phases.Select(p => p.Id).ToList();
        var phaseEnvironments = await lifeCycleDataProvider.GetPhaseEnvironmentsByPhaseIdsAsync(phaseIds, cancellationToken).ConfigureAwait(false);

        // Automatic retention has always preserved successful rollback history, even after a newer
        // release supersedes it. Correcting the current marker must not silently expand automatic deletes.
        var protectedReleaseIds = await GetSuccessfulReleaseIdsAsync(projectId, cancellationToken).ConfigureAwait(false);
        var imported = await LoadImportedHistoryAsync(projectId, cancellationToken).ConfigureAwait(false);

        var envsByPhase = phaseEnvironments.GroupBy(pe => pe.PhaseId).ToDictionary(g => g.Key, g => g.Select(e => e.EnvironmentId).ToList());

        foreach (var phase in phases)
        {
            var effectiveKeepForever = phase.ReleaseRetentionKeepForever ?? lifecycle.ReleaseRetentionKeepForever;
            
            if (effectiveKeepForever) continue;

            var effectiveUnit = phase.ReleaseRetentionUnit ?? lifecycle.ReleaseRetentionUnit;
            var effectiveQuantity = phase.ReleaseRetentionQuantity ?? lifecycle.ReleaseRetentionQuantity;

            var environmentIds = envsByPhase.GetValueOrDefault(phase.Id) ?? new List<int>();

            await EnforceForEnvironmentsAsync(
                projectId, environmentIds, new RetentionWindow(effectiveUnit, effectiveQuantity),
                protectedReleaseIds, imported, cancellationToken).ConfigureAwait(false);
        }

        await PruneExpiredReleasesAsync(projectId, lifecycle, protectedReleaseIds, imported, cancellationToken).ConfigureAwait(false);
    }

    private sealed record RetentionWindow(RetentionPolicyUnit Unit, int Quantity);

    // Octopus history this Squid created (source-map Created rows only — a Reused row is a native resource the import
    // merely pointed at). It is never pruned and never counts against a keep window: it is the only copy of that history.
    private sealed record ImportedHistory(HashSet<int> ReleaseIds, HashSet<int> DeploymentIds);

    private async Task<ImportedHistory> LoadImportedHistoryAsync(int projectId, CancellationToken cancellationToken)
    {
        var sourceMap = repository.QueryNoTracking<OctopusImportSourceMap>();
        var importedReleaseIds = OctopusImportSourceMapQueries.CreatedDestinationIds(sourceMap, OctopusResourceKind.Release);
        var importedDeploymentIds = OctopusImportSourceMapQueries.CreatedDestinationIds(sourceMap, OctopusResourceKind.Deployment);

        var releaseIds = await repository.QueryNoTracking<Persistence.Entities.Deployments.Release>(r => r.ProjectId == projectId && importedReleaseIds.Contains(r.Id))
            .Select(r => r.Id).ToListAsync(cancellationToken).ConfigureAwait(false);

        var deployments = await repository.QueryNoTracking<Deployment>(d => d.ProjectId == projectId && importedDeploymentIds.Contains(d.Id))
            .Select(d => new { d.Id, d.ReleaseId }).ToListAsync(cancellationToken).ConfigureAwait(false);

        // A native release can also own imported deployments. Count pruning must not cascade through them.
        return new ImportedHistory(releaseIds.Concat(deployments.Select(d => d.ReleaseId)).ToHashSet(), deployments.Select(d => d.Id).ToHashSet());
    }

    private async Task EnforceForEnvironmentsAsync(int projectId, List<int> environmentIds, RetentionWindow window, HashSet<int> protectedReleaseIds, ImportedHistory imported, CancellationToken cancellationToken)
    {
        foreach (var environmentId in environmentIds)
        {
            var deployments = await repository
                .QueryNoTracking<Deployment>(d => d.ProjectId == projectId && d.EnvironmentId == environmentId)
                .OrderByDescending(d => d.CreatedDate)
                .ToListAsync(cancellationToken).ConfigureAwait(false);

            deployments.RemoveAll(d => imported.DeploymentIds.Contains(d.Id));

            var deploymentsToDelete = GetDeploymentsExceedingRetention(deployments, window.Unit, window.Quantity, protectedReleaseIds);
            if (deploymentsToDelete.Count == 0) continue;

            var active = await GetReleaseIdsWithActiveDeploymentAsync(projectId, cancellationToken).ConfigureAwait(false);
            var current = await deploymentCompletionDataProvider.GetCurrentlyDeployedReleaseIdsAsync(projectId, cancellationToken).ConfigureAwait(false);
            deploymentsToDelete.RemoveAll(d => active.Contains(d.ReleaseId) || current.Contains(d.ReleaseId));

            if (deploymentsToDelete.Count == 0) continue;

            Log.Information("Retention: deleting {Count} deployments for project {ProjectId} environment {EnvironmentId}", deploymentsToDelete.Count, projectId, environmentId);

            await DeleteDeploymentsCascadeAsync(deploymentsToDelete, cancellationToken).ConfigureAwait(false);
        }
    }

    private async Task DeleteServerTaskDataAsync(List<int> taskIds, CancellationToken cancellationToken)
    {
        if (taskIds.Count == 0) return;

        await eventService.PruneByServerTaskIdsAsync(taskIds, cancellationToken).ConfigureAwait(false);
        await DeploymentHistoryCleanup.DeleteTasksAsync(repository, taskIds, cancellationToken).ConfigureAwait(false);
    }

    private async Task PruneExpiredReleasesAsync(int projectId, Lifecycle lifecycle, HashSet<int> protectedReleaseIds, ImportedHistory imported, CancellationToken cancellationToken)
    {
        if (lifecycle.ReleaseRetentionKeepForever) return;

        if (lifecycle.ReleaseRetentionUnit == RetentionPolicyUnit.Items)
            await PruneReleasesByCountAsync(projectId, lifecycle.ReleaseRetentionQuantity, protectedReleaseIds, imported, cancellationToken).ConfigureAwait(false);
        else
            await PruneReleasesByAgeAsync(projectId, CalculateCutoff(lifecycle.ReleaseRetentionUnit, lifecycle.ReleaseRetentionQuantity), protectedReleaseIds, imported, cancellationToken).ConfigureAwait(false);
    }

    private async Task<List<Persistence.Entities.Deployments.Release>> LoadNativeReleasesAsync(int projectId, ImportedHistory imported, CancellationToken cancellationToken)
    {
        var releases = await repository.QueryNoTracking<Persistence.Entities.Deployments.Release>(r => r.ProjectId == projectId)
            .ToListAsync(cancellationToken).ConfigureAwait(false);

        releases.RemoveAll(r => imported.ReleaseIds.Contains(r.Id));

        return releases;
    }

    // Age-based pruning is conservative: it only removes releases that were NEVER deployed and are
    // past the window. A release that has ever had a deployment is kept (its deployment history is
    // untouched). Currently-deployed releases are always preserved.
    private async Task PruneReleasesByAgeAsync(int projectId, DateTimeOffset cutoff, HashSet<int> protectedReleaseIds, ImportedHistory imported, CancellationToken cancellationToken)
    {
        var releases = await LoadNativeReleasesAsync(projectId, imported, cancellationToken).ConfigureAwait(false);

        var releaseIdsWithDeployments = (await repository.QueryNoTracking<Deployment>(d => d.ProjectId == projectId)
            .Select(d => d.ReleaseId).Distinct().ToListAsync(cancellationToken).ConfigureAwait(false)).ToHashSet();

        var releasesToDelete = GetReleasesExceedingRetention(releases, cutoff, protectedReleaseIds, releaseIdsWithDeployments);

        if (releasesToDelete.Count == 0) return;

        Log.Information("Retention: deleting {Count} releases for project {ProjectId}", releasesToDelete.Count, projectId);

        var releaseIds = releasesToDelete.Select(r => r.Id).ToList();
        await DeleteReleasesWithPackagesAsync(releaseIds, cancellationToken).ConfigureAwait(false);
        await DeploymentHistoryCleanup.DeleteOrphanedSnapshotsAsync(repository, releasesToDelete, [], cancellationToken).ConfigureAwait(false);
    }

    // Count-based pruning keeps the newest N releases per channel and cascade-deletes the rest —
    // including each pruned release's deployments + task data + completions + packages, then
    // ref-count-GCs its snapshots. Currently-deployed releases and releases with an in-progress
    // deployment are always preserved, never counting against (or consuming) the keep window.
    private async Task PruneReleasesByCountAsync(int projectId, int keepCount, HashSet<int> protectedReleaseIds, ImportedHistory imported, CancellationToken cancellationToken)
    {
        if (keepCount <= 0) return;

        var releases = await LoadNativeReleasesAsync(projectId, imported, cancellationToken).ConfigureAwait(false);

        var preservedReleaseIds = await GetPreservedReleaseIdsAsync(projectId, protectedReleaseIds, cancellationToken).ConfigureAwait(false);

        var releasesToDelete = GetReleasesExceedingCount(releases, keepCount, preservedReleaseIds);

        if (releasesToDelete.Count == 0) return;

        Log.Information("Retention: deleting {Count} releases (keep newest {KeepCount} per channel) for project {ProjectId}", releasesToDelete.Count, keepCount, projectId);

        await CascadeDeleteReleasesAsync(projectId, releasesToDelete, cancellationToken).ConfigureAwait(false);
    }

    private async Task<HashSet<int>> GetPreservedReleaseIdsAsync(int projectId, HashSet<int> protectedReleaseIds, CancellationToken cancellationToken)
    {
        var activeReleaseIds = await GetReleaseIdsWithActiveDeploymentAsync(projectId, cancellationToken).ConfigureAwait(false);

        var preserved = new HashSet<int>(protectedReleaseIds);
        preserved.UnionWith(activeReleaseIds);

        return preserved;
    }

    // A release with a deployment whose task is still non-terminal (queued/executing/pausing) is
    // mid-flight — pruning it would yank the release out from under a running deployment. Preserve.
    private async Task<HashSet<int>> GetReleaseIdsWithActiveDeploymentAsync(int projectId, CancellationToken cancellationToken)
    {
        var activeTaskIds = repository.QueryNoTracking<Persistence.Entities.Deployments.ServerTask>(t => TaskState.NonTerminalStates.Contains(t.State))
            .Select(t => t.Id);

        var releaseIds = await repository.QueryNoTracking<Deployment>(d => d.ProjectId == projectId && d.TaskId != null && activeTaskIds.Contains(d.TaskId.Value))
            .Select(d => d.ReleaseId).Distinct().ToListAsync(cancellationToken).ConfigureAwait(false);

        return releaseIds.ToHashSet();
    }

    private async Task CascadeDeleteReleasesAsync(int projectId, List<Persistence.Entities.Deployments.Release> candidates, CancellationToken cancellationToken)
    {
        var candidateIds = candidates.Select(r => r.Id).ToList();

        var deployments = await repository.QueryNoTracking<Deployment>(d => d.ProjectId == projectId && candidateIds.Contains(d.ReleaseId))
            .ToListAsync(cancellationToken).ConfigureAwait(false);

        // Re-validate preservation at delete time. A candidate that gained an in-progress deployment
        // between selection and now (someone deploys a beyond-window release just as retention runs)
        // is spared ENTIRELY — its deployments, packages, release and snapshots are all kept — so we
        // never delete an in-flight deployment. The release-delete guard below covers the residual
        // window for any deployment created after this re-check.
        var activeReleaseIds = await GetReleaseIdsWithActiveDeploymentAsync(projectId, cancellationToken).ConfigureAwait(false);
        var current = await deploymentCompletionDataProvider.GetCurrentlyDeployedReleaseIdsAsync(projectId, cancellationToken).ConfigureAwait(false);
        var releasesToDelete = candidates.Where(r => !activeReleaseIds.Contains(r.Id) && !current.Contains(r.Id)).ToList();

        if (releasesToDelete.Count == 0) return;

        var releaseIds = releasesToDelete.Select(r => r.Id).ToList();
        var releaseIdSet = releaseIds.ToHashSet();

        // Delete only the deployments captured for the releases we are actually pruning. A deployment
        // created after the capture above is never in this list (so an in-flight deploy is never
        // killed); the release-delete guard then skips a release such a deployment now references.
        var deploymentsToDelete = deployments.Where(d => releaseIdSet.Contains(d.ReleaseId)).ToList();

        await DeleteDeploymentsCascadeAsync(deploymentsToDelete, cancellationToken).ConfigureAwait(false);

        await DeleteReleasesWithPackagesAsync(releaseIds, cancellationToken).ConfigureAwait(false);

        await DeploymentHistoryCleanup.DeleteOrphanedSnapshotsAsync(repository, releasesToDelete, deploymentsToDelete, cancellationToken).ConfigureAwait(false);
    }

    private async Task DeleteDeploymentsCascadeAsync(List<Deployment> deployments, CancellationToken cancellationToken)
    {
        if (deployments.Count == 0) return;

        var ids = deployments.Select(d => d.Id).ToList();
        var taskIds = deployments.Where(d => d.TaskId.HasValue).Select(d => d.TaskId!.Value).Distinct().ToList();

        // Delete the deployment LAST (it is the retention anchor): if a child delete crashes
        // mid-way, the surviving deployment is re-selected next run and the cleanup retries
        // idempotently, so nothing is left permanently orphaned.
        await DeleteServerTaskDataAsync(taskIds, cancellationToken).ConfigureAwait(false);
        await deploymentCompletionDataProvider.DeleteByDeploymentIdsAsync(ids, cancellationToken).ConfigureAwait(false);
        await deploymentDataProvider.DeleteDeploymentsAsync(ids, cancellationToken).ConfigureAwait(false);
    }

    private async Task DeleteReleasesWithPackagesAsync(List<int> releaseIds, CancellationToken cancellationToken)
    {
        // Atomic anti-race guard: re-check at DELETE time that no deployment references the
        // release. A deployment created between the in-memory read above and these deletes
        // (e.g. someone deploys a beyond-window release just as retention runs) must protect its
        // release. The subquery re-evaluates per DELETE, so such a release is excluded from BOTH
        // deletes — never leaving a release without its packages, nor a deployment whose release
        // was pruned. (Its snapshots are likewise kept: the surviving release and the new
        // deployment both still reference them, so DeleteOrphanedSnapshotsAsync skips them.)
        var releaseIdsReferencedByDeployment = repository.QueryNoTracking<Deployment>().Select(d => d.ReleaseId);

        // Children before parent: delete package selections, then the release (the anchor) last,
        // so a mid-sequence crash leaves the release for the next run to retry idempotently.
        await repository.ExecuteDeleteAsync<ReleaseSelectedPackage>(p => releaseIds.Contains(p.ReleaseId) && !releaseIdsReferencedByDeployment.Contains(p.ReleaseId), cancellationToken).ConfigureAwait(false);
        await repository.ExecuteDeleteAsync<Persistence.Entities.Deployments.Release>(r => releaseIds.Contains(r.Id) && !releaseIdsReferencedByDeployment.Contains(r.Id), cancellationToken).ConfigureAwait(false);
    }

    public static List<Persistence.Entities.Deployments.Release> GetReleasesExceedingRetention(List<Persistence.Entities.Deployments.Release> releases, DateTimeOffset cutoff, HashSet<int> currentlyDeployedReleaseIds, HashSet<int> releaseIdsWithDeployments)
    {
        var result = new List<Persistence.Entities.Deployments.Release>();

        foreach (var release in releases)
        {
            if (currentlyDeployedReleaseIds.Contains(release.Id)) continue;

            if (releaseIdsWithDeployments.Contains(release.Id)) continue;

            if (release.CreatedDate >= cutoff) continue;

            result.Add(release);
        }

        return result;
    }

    // Keep the newest keepCount releases per channel; everything older is eligible unless preserved
    // (currently deployed or mid-flight). Ordering is CreatedDate desc, then Id desc as a stable
    // tiebreaker so two releases created in the same instant rank deterministically.
    public static List<Persistence.Entities.Deployments.Release> GetReleasesExceedingCount(List<Persistence.Entities.Deployments.Release> releases, int keepCount, HashSet<int> preservedReleaseIds)
    {
        var result = new List<Persistence.Entities.Deployments.Release>();

        foreach (var channelGroup in releases.GroupBy(r => r.ChannelId))
        {
            var ordered = channelGroup.OrderByDescending(r => r.CreatedDate).ThenByDescending(r => r.Id).ToList();

            foreach (var release in ordered.Skip(keepCount))
            {
                if (preservedReleaseIds.Contains(release.Id)) continue;

                result.Add(release);
            }
        }

        return result;
    }

    public static List<Deployment> GetDeploymentsExceedingRetention(List<Deployment> deployments, RetentionPolicyUnit unit, int quantity, HashSet<int> currentlyDeployedReleaseIds)
    {
        var result = new List<Deployment>();

        if (unit == RetentionPolicyUnit.Days || unit == RetentionPolicyUnit.Weeks ||
            unit == RetentionPolicyUnit.Months || unit == RetentionPolicyUnit.Years)
        {
            var cutoff = CalculateCutoff(unit, quantity);

            foreach (var deployment in deployments)
            {
                if (currentlyDeployedReleaseIds.Contains(deployment.ReleaseId)) continue;
                
                if (deployment.CreatedDate >= cutoff) continue;

                result.Add(deployment);
            }
        }

        return result;
    }

    private static DateTimeOffset CalculateCutoff(RetentionPolicyUnit unit, int quantity)
    {
        var now = DateTimeOffset.UtcNow;

        return unit switch
        {
            RetentionPolicyUnit.Days => now.AddDays(-quantity),
            RetentionPolicyUnit.Weeks => now.AddDays(-quantity * 7),
            RetentionPolicyUnit.Months => now.AddMonths(-quantity),
            RetentionPolicyUnit.Years => now.AddYears(-quantity),
            _ => now
        };
    }

    private async Task<HashSet<int>> GetSuccessfulReleaseIdsAsync(int projectId, CancellationToken cancellationToken)
    {
        var completions = await deploymentCompletionDataProvider
            .GetLatestSuccessfulCompletionsAsync(projectId, cancellationToken).ConfigureAwait(false);

        if (completions.Count == 0) return new HashSet<int>();

        var deploymentIds = completions.Select(c => c.DeploymentId).Distinct().ToList();

        var releaseIds = await releaseDataProvider
            .GetReleaseIdsByDeploymentIdsAsync(deploymentIds, cancellationToken).ConfigureAwait(false);

        return releaseIds.ToHashSet();
    }
}
