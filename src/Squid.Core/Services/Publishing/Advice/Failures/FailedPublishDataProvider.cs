using Squid.Core.Persistence.Db;
using Squid.Core.Persistence.Entities.Deployments;
using Squid.Core.Services.Apps;
using Squid.Core.Services.Deployments.ServerTask;
using Squid.Core.Services.Deployments.Snapshots;
using Squid.Core.Services.Publishing.Outcomes;
using Squid.Message.Enums;
using Squid.Message.Enums.Deployments;
using Squid.Message.Models.Deployments.Variable;
using ActivityLogEntity = Squid.Core.Persistence.Entities.Deployments.ActivityLog;
using ProjectEntity = Squid.Core.Persistence.Entities.Deployments.Project;

namespace Squid.Core.Services.Publishing.Advice.Failures;

/// <summary>The last publish of an app, which failed for a reason an AI may be asked about. <paramref name="MachineId"/>: of the server that said why, null when none did.</summary>
internal sealed record FailedPublish(ProjectEntity App, int TaskId, int DeploymentId, int EnvironmentId, string Code, string Detail, int? MachineId, BuiltInPackage Package);

internal interface IFailedPublishDataProvider : IScopedDependency
{
    /// <summary>Null unless the task is the one of the app's last publish, that publish is over and failed, the reason is one of those an AI may be asked about, and its package is still there.</summary>
    Task<FailedPublish> FindAsync(int spaceId, int projectId, int taskId, CancellationToken ct);

    /// <summary>The last lines of the step that failed, on the server that failed; empty when no step says it did.</summary>
    Task<List<string>> GetOutputAsync(FailedPublish failed, int maxLines, CancellationToken ct);

    /// <summary>The variables as the publish took them, stored as they are.</summary>
    Task<List<VariableDto>> GetUsedVariablesAsync(FailedPublish failed, CancellationToken ct);

    /// <summary>The variables the app has now, its library sets included, stored as they are.</summary>
    Task<List<Variable>> GetVariablesNowAsync(FailedPublish failed, CancellationToken ct);
}

internal sealed class FailedPublishDataProvider(IRepository repository, IAppPlacementDataProvider apps, IAppQueryDataProvider publishes, IDeploymentSnapshotService snapshots, IServerTaskLogDataProvider logs) : IFailedPublishDataProvider
{
    public async Task<FailedPublish> FindAsync(int spaceId, int projectId, int taskId, CancellationToken ct)
    {
        if (await apps.FindAppAsync(spaceId, projectId, ct).ConfigureAwait(false) is not { } app) return null;

        var last = AppProjection.LatestOf(await publishes.GetLatestPublishesAsync([app.Id], ct).ConfigureAwait(false));

        if (last?.TaskId != taskId || AppProjection.ProblemOf(last) is not { } problem || !PublishHelp.MayAskAi(problem.Code)) return null;
        if (await FindPackageAsync(app, last.ReleaseId, ct).ConfigureAwait(false) is not { } package) return null;

        return new FailedPublish(app, taskId, last.DeploymentId, last.EnvironmentId, problem.Code, problem.Detail, PublishOutcomeJson.Read(last.TaskJson).FirstOrDefault(o => o.FailureCode != null)?.MachineId, package);
    }

    // As the app's page finds it: a release that could mean more than one version of the package says nothing.
    private async Task<BuiltInPackage> FindPackageAsync(ProjectEntity app, int releaseId, CancellationToken ct)
    {
        if (PublishedProjectMarker.TryParse(app.Json)?.PackageId is not { Length: > 0 } packageId) return null;

        var used = await publishes.GetReleasePackagesAsync([releaseId], app.SpaceId, packageId, ct).ConfigureAwait(false);

        if (used.Count != 1) return null;

        var id = used[0].PackageRowId;

        return await repository.QueryNoTracking<BuiltInPackage>(p => p.Id == id).FirstOrDefaultAsync(ct).ConfigureAwait(false);
    }

    public async Task<List<string>> GetOutputAsync(FailedPublish failed, int maxLines, CancellationToken ct)
    {
        var steps = await repository.QueryNoTracking<ActivityLogEntity>(n => n.ServerTaskId == failed.TaskId && n.NodeType == DeploymentActivityLogNodeType.Action && n.Status == DeploymentActivityLogNodeStatus.Failed).OrderByDescending(n => n.Id).ToListAsync(ct).ConfigureAwait(false);
        var server = failed.MachineId == null ? null : await repository.QueryNoTracking<Machine>(m => m.Id == failed.MachineId).Select(m => m.Name).FirstOrDefaultAsync(ct).ConfigureAwait(false);
        var step = steps.FirstOrDefault(s => server == null || Deployments.ActivityLog.ActivityNodeNames.TargetOf(s.Name) == server);

        if (step == null) return [];

        return (await logs.GetLatestLogsPerNodeAsync(failed.TaskId, [step.Id], maxLines, ct).ConfigureAwait(false)).Select(l => l.MessageText).ToList();
    }

    public async Task<List<VariableDto>> GetUsedVariablesAsync(FailedPublish failed, CancellationToken ct)
    {
        var snapshotId = await repository.QueryNoTracking<Deployment>(d => d.Id == failed.DeploymentId).Select(d => d.VariableSetSnapshotId).FirstOrDefaultAsync(ct).ConfigureAwait(false);

        return snapshotId == null ? [] : (await snapshots.LoadVariableSetSnapshotAsync(snapshotId.Value, ct).ConfigureAwait(false)).Data.Variables;
    }

    public async Task<List<Variable>> GetVariablesNowAsync(FailedPublish failed, CancellationToken ct)
    {
        var included = failed.App.GetIncludedLibraryVariableSetIdList();
        var sets = await repository.QueryNoTracking<LibraryVariableSet>(l => included.Contains(l.Id)).Select(l => l.VariableSetId).ToListAsync(ct).ConfigureAwait(false);

        sets.Add(failed.App.VariableSetId);

        return await repository.QueryNoTracking<Variable>(v => sets.Contains(v.VariableSetId)).ToListAsync(ct).ConfigureAwait(false);
    }
}
