using Squid.Core.Persistence.Db;
using Squid.Core.Persistence.Entities.Deployments;
using Squid.Core.Services.Deployments.LifeCycle;
using Squid.Core.Services.Deployments.ServerTask;
using Squid.Core.Services.OctopusImport.Octopus;
using Squid.Core.Services.OctopusImport.SourceMap;
using Squid.Core.Services.OctopusImport;
using Squid.Message.Commands.Deployments.Release;
using Squid.Message.Enums;
using Squid.Message.Enums.OctopusImport;
using Squid.Message.Models.ProjectTriggers;

namespace Squid.Core.Services.ProjectTriggers.Actions;

public sealed record TriggerActionMachine(string EnvironmentIds, MachineHealthStatus HealthStatus);

public sealed record TriggerPackageAction(int Id, string Name, string ActionType);

public sealed record TriggerReleaseCandidate(int ReleaseId, int SnapshotId);

public interface ITriggerActionDataProvider : IScopedDependency
{
    bool HasActiveTransaction { get; }

    Task<Project> GetEnabledProjectAsync(int spaceId, int projectId, CancellationToken ct);

    Task<bool> ReleaseExistsAsync(int spaceId, int projectId, int releaseId, int? channelId, CancellationToken ct);

    Task<int?> GetLatestReleaseIdAsync(int spaceId, int projectId, int channelId, CancellationToken ct);

    Task<bool> IsFirstPhaseEnvironmentAsync(int spaceId, int projectId, int channelId, int environmentId, CancellationToken ct);

    Task<bool> HasActiveDeploymentAsync(int spaceId, int projectId, int environmentId, int releaseId, CancellationToken ct);

    Task<int> CountEnvironmentsAsync(int spaceId, int[] environmentIds, CancellationToken ct);

    Task<List<TriggerActionMachine>> GetEnabledMachinesAsync(int spaceId, int[] machineIds, CancellationToken ct);

    Task<int?> GetReleaseProcessIdAsync(int spaceId, int projectId, int? channelId, CancellationToken ct);

    Task<int> CountFeedsAsync(int spaceId, int[] feedIds, CancellationToken ct);

    Task<List<TriggerPackageAction>> GetApplicablePackageActionsAsync(
        int processId, int channelId, CancellationToken ct);

    Task<List<DeploymentActionProperty>> GetActionPropertiesAsync(int[] actionIds, CancellationToken ct);

    Task LockReleaseVersionAsync(int channelId, CancellationToken ct);

    Task<List<string>> GetReleaseVersionsAsync(int spaceId, int projectId, int channelId, CancellationToken ct);

    Task<List<TriggerReleaseCandidate>> FindReleasesMatchingPackagesAsync(int spaceId, int projectId, int channelId,
        IReadOnlyList<CreateReleaseSelectedPackageDto> packages, CancellationToken ct);

    IAsyncEnumerable<SuccessfulTriggerDeployment> ReadSuccessfulDeploymentsAsync(
        int spaceId, int projectId, int environmentId, int? channelId, int? deploymentId);
}

public sealed partial class TriggerActionDataProvider : ITriggerActionDataProvider
{
    private const int ReleaseVersionLockNamespace = 0x53515456; // SQTV; channel IDs are globally unique.
    private readonly IRepository _repository;

    public TriggerActionDataProvider(IRepository repository)
    {
        _repository = repository;
    }

    public bool HasActiveTransaction
    {
        get
        {
            return _repository.Database.CurrentTransaction != null;
        }
    }

    public async Task<Project> GetEnabledProjectAsync(int spaceId, int projectId, CancellationToken ct)
    {
        return await _repository.QueryNoTracking<Project>(
                p => p.Id == projectId && p.SpaceId == spaceId && !p.IsDisabled)
            .SingleOrDefaultAsync(ct).ConfigureAwait(false);
    }

    public async Task<bool> ReleaseExistsAsync(
        int spaceId, int projectId, int releaseId, int? channelId, CancellationToken ct)
    {
        var candidates = from release in _repository.QueryNoTracking<Release>(
                             r => r.Id == releaseId && r.ProjectId == projectId && r.SpaceId == spaceId)
                         join channel in _repository.QueryNoTracking<Channel>(
                             c => c.ProjectId == projectId && c.SpaceId == spaceId)
                             on release.ChannelId equals channel.Id
                         where channelId == null || channel.Id == channelId
                         select release.Id;

        return await candidates.AnyAsync(ct).ConfigureAwait(false);
    }

    public Task<int?> GetLatestReleaseIdAsync(int spaceId, int projectId, int channelId, CancellationToken ct)
    {
        return _repository.QueryNoTracking<Release>(r => r.SpaceId == spaceId && r.ProjectId == projectId && r.ChannelId == channelId)
            .OrderByDescending(r => r.CreatedDate).ThenByDescending(r => r.Id)
            .Select(r => (int?)r.Id).FirstOrDefaultAsync(ct);
    }

    public async Task<bool> IsFirstPhaseEnvironmentAsync(int spaceId, int projectId, int channelId, int environmentId, CancellationToken ct)
    {
        var lifecycleId = await (
            from project in _repository.QueryNoTracking<Project>(p => p.Id == projectId && p.SpaceId == spaceId)
            join channel in _repository.QueryNoTracking<Channel>(c => c.Id == channelId && c.SpaceId == spaceId)
                on project.Id equals channel.ProjectId
            join lifecycle in _repository.QueryNoTracking<Lifecycle>(l => l.SpaceId == spaceId)
                on (channel.LifecycleId ?? project.LifecycleId) equals lifecycle.Id
            select (int?)lifecycle.Id).FirstOrDefaultAsync(ct).ConfigureAwait(false);

        if (!lifecycleId.HasValue) return false;

        var phases = await _repository.QueryNoTracking<LifecyclePhase>(p => p.LifecycleId == lifecycleId.Value)
            .OrderBy(p => p.SortOrder).ThenBy(p => p.Id)
            .ToListAsync(ct).ConfigureAwait(false);

        if (phases.Count == 0) return false;

        var phaseIds = phases.Select(p => p.Id).ToList();
        var phaseEnvironments = await _repository.QueryNoTracking<LifecyclePhaseEnvironment>(e => phaseIds.Contains(e.PhaseId))
            .ToListAsync(ct).ConfigureAwait(false);

        var progression = LifecycleProgressionEvaluator.EvaluatePhases(phases, phaseEnvironments, []);

        return progression.AllowedEnvironmentIds.Contains(environmentId);
    }

    public Task<bool> HasActiveDeploymentAsync(int spaceId, int projectId, int environmentId, int releaseId, CancellationToken ct)
    {
        var now = DateTimeOffset.UtcNow;
        var triggerRuns = _repository.QueryNoTracking<ProjectTriggerRun>();
        var importedTaskIds = OctopusImportSourceMapQueries.CreatedDestinationIds(
            _repository.QueryNoTracking<OctopusImportSourceMap>(), OctopusResourceKind.ServerTask);

        var query = from deployment in _repository.QueryNoTracking<Deployment>(
                        d => d.SpaceId == spaceId && d.ProjectId == projectId && d.EnvironmentId == environmentId
                             && d.ReleaseId == releaseId && d.MachineId == 0)
                    join task in _repository.QueryNoTracking<ServerTask>(
                        t => t.SpaceId == spaceId && t.ProjectId == projectId && t.EnvironmentId == environmentId)
                        on deployment.TaskId equals (int?)task.Id
                    where (task.State == TaskState.Pending || task.State == TaskState.Executing
                           || task.State == TaskState.Paused || task.State == TaskState.Cancelling)
                          && !(task.State == TaskState.Pending && task.QueueTime > now)
                          && !importedTaskIds.Contains(task.Id)
                          && !(task.State == TaskState.Pending && string.IsNullOrEmpty(task.JobId)
                               && triggerRuns.Any(r => r.DeploymentId == deployment.Id && r.TaskId == task.Id
                                   && r.Status == ProjectTriggerRunStatuses.Failed))
                    select deployment.Id;

        return query.AnyAsync(ct);
    }

    public async Task<int> CountEnvironmentsAsync(int spaceId, int[] environmentIds, CancellationToken ct)
    {
        return await _repository.CountAsync<Persistence.Entities.Deployments.Environment>(
            e => environmentIds.Contains(e.Id) && e.SpaceId == spaceId, ct).ConfigureAwait(false);
    }

    public async Task<List<TriggerActionMachine>> GetEnabledMachinesAsync(
        int spaceId, int[] machineIds, CancellationToken ct)
    {
        return await _repository.QueryNoTracking<Machine>(
                m => machineIds.Contains(m.Id) && m.SpaceId == spaceId && !m.IsDisabled)
            .Select(m => new TriggerActionMachine(m.EnvironmentIds, m.HealthStatus))
            .ToListAsync(ct).ConfigureAwait(false);
    }

    public async Task<int?> GetReleaseProcessIdAsync(
        int spaceId, int projectId, int? channelId, CancellationToken ct)
    {
        var scope = from project in _repository.QueryNoTracking<Project>(
                        p => p.Id == projectId && p.SpaceId == spaceId && !p.IsDisabled)
                    join channel in _repository.QueryNoTracking<Channel>(
                        c => c.SpaceId == spaceId && c.Id == channelId) on project.Id equals channel.ProjectId
                    join process in _repository.QueryNoTracking<DeploymentProcess>(
                        p => p.SpaceId == spaceId && p.ProjectId == projectId)
                        on project.DeploymentProcessId equals process.Id
                    select (int?)process.Id;

        return await scope.SingleOrDefaultAsync(ct).ConfigureAwait(false);
    }

    public async Task<int> CountFeedsAsync(int spaceId, int[] feedIds, CancellationToken ct)
    {
        return await _repository.CountAsync<Persistence.Entities.Deployments.ExternalFeed>(
            f => f.SpaceId == spaceId && feedIds.Contains(f.Id), ct).ConfigureAwait(false);
    }

    public async Task<List<TriggerPackageAction>> GetApplicablePackageActionsAsync(
        int processId, int channelId, CancellationToken ct)
    {
        var channels = _repository.QueryNoTracking<ActionChannel>();
        var query = from step in _repository.QueryNoTracking<DeploymentStep>(
                        s => s.ProcessId == processId && !s.IsDisabled)
                    join action in _repository.QueryNoTracking<DeploymentAction>(a => !a.IsDisabled)
                        on step.Id equals action.StepId
                    where !channels.Any(c => c.ActionId == action.Id)
                          || channels.Any(c => c.ActionId == action.Id && c.ChannelId == channelId)
                    orderby step.StepOrder, step.Id, action.ActionOrder, action.Id
                    select new TriggerPackageAction(action.Id, action.Name, action.ActionType);

        return await query.ToListAsync(ct).ConfigureAwait(false);
    }

    public async Task<List<DeploymentActionProperty>> GetActionPropertiesAsync(int[] actionIds, CancellationToken ct)
    {
        return await _repository.QueryNoTracking<DeploymentActionProperty>(p => actionIds.Contains(p.ActionId))
            .ToListAsync(ct).ConfigureAwait(false);
    }

    public async Task LockReleaseVersionAsync(int channelId, CancellationToken ct)
    {
        await _repository.Database.ExecuteSqlInterpolatedAsync(
            $"SELECT pg_advisory_xact_lock({ReleaseVersionLockNamespace}, {channelId})", ct).ConfigureAwait(false);
    }

    public async Task<List<TriggerReleaseCandidate>> FindReleasesMatchingPackagesAsync(int spaceId, int projectId, int channelId,
        IReadOnlyList<CreateReleaseSelectedPackageDto> packages, CancellationToken ct)
    {
        var selections = (packages ?? []).Where(p => p != null).ToList();

        if (selections.Count == 0 || selections.Count != (packages?.Count ?? 0)) return [];

        var first = selections[0];
        var firstAction = (first.ActionName ?? string.Empty).ToUpperInvariant();
        var firstReference = (first.PackageReferenceName ?? string.Empty).ToUpperInvariant();

        var candidates = await (
                from release in _repository.QueryNoTracking<Release>(
                    r => r.SpaceId == spaceId && r.ProjectId == projectId && r.ChannelId == channelId)
                join package in _repository.QueryNoTracking<ReleaseSelectedPackage>(
                    p => p.FeedId == first.FeedId && p.Version == first.Version
                        && p.ActionName.ToUpper() == firstAction && (p.PackageReferenceName ?? string.Empty).ToUpper() == firstReference)
                    on release.Id equals package.ReleaseId
                join snapshot in _repository.QueryNoTracking<DeploymentProcessSnapshot>()
                    on release.ProjectDeploymentProcessSnapshotId equals snapshot.Id
                select new { release.Id, release.ProjectDeploymentProcessSnapshotId })
            .Distinct()
            .OrderByDescending(r => r.Id)
            .ToListAsync(ct).ConfigureAwait(false);

        if (candidates.Count == 0) return [];

        var candidateIds = candidates.Select(r => r.Id).ToArray();
        var stored = await _repository.QueryNoTracking<ReleaseSelectedPackage>(
                p => candidateIds.Contains(p.ReleaseId))
            .ToListAsync(ct).ConfigureAwait(false);
        var byRelease = stored.ToLookup(p => p.ReleaseId);

        var matches = new List<TriggerReleaseCandidate>();
        foreach (var candidate in candidates)
        {
            var rows = byRelease[candidate.Id];

            if (selections.All(selection => rows.Any(row => row.FeedId == selection.FeedId
                && string.Equals(row.ActionName, selection.ActionName, StringComparison.OrdinalIgnoreCase)
                && string.Equals(row.PackageReferenceName ?? string.Empty, selection.PackageReferenceName ?? string.Empty, StringComparison.OrdinalIgnoreCase)
                && string.Equals(row.Version, selection.Version, StringComparison.Ordinal))))
                matches.Add(new TriggerReleaseCandidate(candidate.Id, candidate.ProjectDeploymentProcessSnapshotId));
        }

        return matches;
    }

    public async Task<List<string>> GetReleaseVersionsAsync(
        int spaceId, int projectId, int channelId, CancellationToken ct)
    {
        return await _repository.QueryNoTracking<Release>(
                r => r.ProjectId == projectId && r.SpaceId == spaceId && r.ChannelId == channelId)
            .Select(r => r.Version).ToListAsync(ct).ConfigureAwait(false);
    }
}
