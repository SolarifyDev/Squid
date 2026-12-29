using Squid.Core.Persistence.Db;
using Squid.Core.Persistence.Entities.Apps;
using Squid.Core.Persistence.Entities.Deployments;
using Squid.Core.Services.Authorization.Scopes;
using Squid.Message.Enums.Apps;
using Squid.Message.Models.Deployments.Runbook;
using Squid.Message.Requests.Apps;
using ProjectEntity = Squid.Core.Persistence.Entities.Deployments.Project;
using ReleaseEntity = Squid.Core.Persistence.Entities.Deployments.Release;
using ServerTaskEntity = Squid.Core.Persistence.Entities.Deployments.ServerTask;
using SpaceEntity = Squid.Core.Persistence.Entities.Deployments.Space;

namespace Squid.Core.Services.Apps.Setups;

/// <summary>A run with its newest attempt; no attempt before it published. <paramref name="TaskState"/>: of the attempt's deployment, null without one.</summary>
public sealed record AppSetupState(AppSetupRun Run, AppSetupAttempt Attempt, string TaskState = null)
{
    /// <summary>Every attempt, oldest first.</summary>
    public IReadOnlyList<AppSetupAttempt> Attempts { get; init; } = Attempt == null ? [] : [Attempt];

    /// <summary>The run failed and the app was published again since, by a run or otherwise.</summary>
    public bool IsOutdated { get; init; }

    /// <summary>The newest deployment it made or knew of.</summary>
    public int NewestDeploymentId => Math.Max(Run.SeenDeploymentId, Attempts.Max(a => a.DeploymentId) ?? 0);
}

/// <summary>A deployment made after a run was started: its version, and who asked for it.</summary>
public sealed record AppSetupRival(int DeploymentId, int? TaskId, int DeployedBy, string Version, int EnvironmentId);

/// <summary>The reads of the runs that publish apps.</summary>
public interface IAppSetupDataProvider : IScopedDependency
{
    Task<AppSetupState> FindAsync(int runId, CancellationToken ct);

    /// <summary>The runs of the space the caller may see, newest first: those of the apps they may see, and their own that have no app yet.</summary>
    Task<(int Total, List<AppSetupState> Items)> ListAsync(ListAppSetupsRequest request, int? callerId, CancellationToken ct);

    /// <summary>The open run of a package; null when it ended meanwhile.</summary>
    Task<AppSetupState> FindOpenAsync(int spaceId, string packageId, CancellationToken ct);

    /// <summary>How long the space keeps finished runs; null when it did not choose, or is gone.</summary>
    Task<RunbookRunRetentionPolicy> GetRetentionPolicyAsync(int spaceId, CancellationToken ct);

    /// <summary>Whether the caller may see this run through its app, also when the app was deleted since; false for a run that has none.</summary>
    Task<bool> IsVisibleAsync(int runId, CancellationToken ct);

    /// <summary>Whether the project and its space are both still there.</summary>
    Task<bool> AppExistsAsync(int spaceId, int projectId, CancellationToken ct);

    /// <summary>The project's deployments that are newer than the given one, oldest first.</summary>
    Task<List<AppSetupRival>> GetDeploymentsAfterAsync(int projectId, int deploymentId, CancellationToken ct);
}

public sealed class AppSetupDataProvider(IRepository repository, IResourceScopeFilter scopes) : IAppSetupDataProvider
{
    private static readonly AppSetupStatus[] Open = [AppSetupStatus.Queued, AppSetupStatus.Running, AppSetupStatus.Waiting];

    public async Task<AppSetupState> FindAsync(int runId, CancellationToken ct)
    {
        var run = await repository.QueryNoTracking<AppSetupRun>(r => r.Id == runId).FirstOrDefaultAsync(ct).ConfigureAwait(false);

        return run == null ? null : (await WithAttemptsAsync([run], ct).ConfigureAwait(false))[0];
    }

    public async Task<(int Total, List<AppSetupState> Items)> ListAsync(ListAppSetupsRequest request, int? callerId, CancellationToken ct)
    {
        var spaceId = request.SpaceId.GetValueOrDefault();
        var ofVisibleApps = await scopes.RestrictAsync(repository.QueryNoTracking<AppSetupRun>(r => r.ProjectId != null), ct).ConfigureAwait(false);
        var runs = repository.QueryNoTracking<AppSetupRun>(r => r.SpaceId == spaceId).Where(r => (r.ProjectId == null && r.UserId == callerId) || ofVisibleApps.Any(v => v.Id == r.Id));

        if (request.ProjectId is { } projectId) runs = runs.Where(r => r.ProjectId == projectId);
        if (request.OpenOnly) runs = runs.Where(r => Open.Contains(r.Status));

        var total = await runs.CountAsync(ct).ConfigureAwait(false);
        var page = await runs.OrderByDescending(r => r.Id).Skip(request.Skip).Take(request.Take).ToListAsync(ct).ConfigureAwait(false);

        return (total, await WithAttemptsAsync(page, ct).ConfigureAwait(false));
    }

    public async Task<AppSetupState> FindOpenAsync(int spaceId, string packageId, CancellationToken ct)
    {
        var name = packageId.ToLowerInvariant();
        var run = await repository.QueryNoTracking<AppSetupRun>(r => r.SpaceId == spaceId && r.PackageId.ToLower() == name && Open.Contains(r.Status)).FirstOrDefaultAsync(ct).ConfigureAwait(false);

        return run == null ? null : new AppSetupState(run, null);
    }

    public async Task<bool> IsVisibleAsync(int runId, CancellationToken ct)
    {
        var visible = await scopes.RestrictAsync(repository.QueryNoTracking<AppSetupRun>(r => r.Id == runId && r.ProjectId != null), ct).ConfigureAwait(false);

        return await visible.AnyAsync(ct).ConfigureAwait(false);
    }

    public Task<RunbookRunRetentionPolicy> GetRetentionPolicyAsync(int spaceId, CancellationToken ct) => repository.QueryNoTracking<SpaceEntity>(s => s.Id == spaceId).Select(s => s.AppRunRetentionPolicy).SingleOrDefaultAsync(ct);

    public Task<bool> AppExistsAsync(int spaceId, int projectId, CancellationToken ct)
    {
        var spaces = repository.QueryNoTracking<SpaceEntity>(s => s.Id == spaceId);

        return repository.QueryNoTracking<ProjectEntity>(p => p.Id == projectId && spaces.Any(s => s.Id == p.SpaceId)).AnyAsync(ct);
    }

    public async Task<List<AppSetupRival>> GetDeploymentsAfterAsync(int projectId, int deploymentId, CancellationToken ct)
    {
        var newer = from d in repository.QueryNoTracking<Deployment>(d => d.ProjectId == projectId && d.Id > deploymentId)
                    join r in repository.QueryNoTracking<ReleaseEntity>() on d.ReleaseId equals r.Id
                    orderby d.Id
                    select new AppSetupRival(d.Id, d.TaskId, d.DeployedBy, r.Version, d.EnvironmentId);

        return await newer.ToListAsync(ct).ConfigureAwait(false);
    }

    private async Task<List<AppSetupState>> WithAttemptsAsync(List<AppSetupRun> runs, CancellationToken ct)
    {
        var ids = runs.Select(r => r.Id).ToList();
        var read = from a in repository.QueryNoTracking<AppSetupAttempt>(a => ids.Contains(a.RunId))
                   join t in repository.QueryNoTracking<ServerTaskEntity>() on a.TaskId equals (int?)t.Id into tasks
                   from t in tasks.DefaultIfEmpty()
                   orderby a.Number
                   select new { Attempt = a, TaskState = t.State };
        var attempts = await read.ToListAsync(ct).ConfigureAwait(false);

        var byRun = attempts.ToLookup(a => a.Attempt.RunId);

        return await MarkOutdatedAsync(runs.Select(r => (Run: r, Last: byRun[r.Id].LastOrDefault())).Select(x => new AppSetupState(x.Run, x.Last?.Attempt, x.Last?.TaskState) { Attempts = byRun[x.Run.Id].Select(a => a.Attempt).ToList() }).ToList(), ct).ConfigureAwait(false);
    }

    // Only failed runs are asked about, so a page that follows one that goes on costs nothing more.
    private async Task<List<AppSetupState>> MarkOutdatedAsync(List<AppSetupState> states, CancellationToken ct)
    {
        var failed = states.Where(s => s.Run.Status == AppSetupStatus.Failed).ToList();

        if (failed.Count == 0) return states;

        var newestRuns = await NewestRunsAsync(failed, ct).ConfigureAwait(false);
        var newestDeployments = await NewestDeploymentsAsync(failed, ct).ConfigureAwait(false);

        return states.Select(s => s.Run.Status == AppSetupStatus.Failed ? s with { IsOutdated = newestRuns.GetValueOrDefault(PackageOf(s.Run)) > s.Run.Id || s.Run.ProjectId is { } app && newestDeployments.GetValueOrDefault(app) > s.NewestDeploymentId } : s).ToList();
    }

    private async Task<Dictionary<(int, string), int>> NewestRunsAsync(List<AppSetupState> failed, CancellationToken ct)
    {
        var spaces = failed.Select(s => s.Run.SpaceId).Distinct().ToList();
        var names = failed.Select(s => s.Run.PackageId.ToLowerInvariant()).Distinct().ToList();
        var newest = await repository.QueryNoTracking<AppSetupRun>(r => spaces.Contains(r.SpaceId) && names.Contains(r.PackageId.ToLower())).GroupBy(r => new { r.SpaceId, Name = r.PackageId.ToLower() }).Select(g => new { g.Key.SpaceId, g.Key.Name, Id = g.Max(r => r.Id) }).ToListAsync(ct).ConfigureAwait(false);

        return newest.ToDictionary(n => (n.SpaceId, n.Name), n => n.Id);
    }

    private Task<Dictionary<int, int>> NewestDeploymentsAsync(List<AppSetupState> failed, CancellationToken ct)
    {
        var apps = failed.Where(s => s.Run.ProjectId != null).Select(s => s.Run.ProjectId.Value).Distinct().ToList();

        return repository.QueryNoTracking<Deployment>(d => apps.Contains(d.ProjectId)).GroupBy(d => d.ProjectId).Select(g => new { g.Key, Id = g.Max(d => d.Id) }).ToDictionaryAsync(g => g.Key, g => g.Id, ct);
    }

    private static (int, string) PackageOf(AppSetupRun run) => (run.SpaceId, run.PackageId.ToLowerInvariant());
}
