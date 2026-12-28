using Squid.Core.Persistence.Db;
using Squid.Core.Services.DeploymentExecution.Filtering;
using Squid.Core.Services.Deployments.Snapshots;
using Squid.Core.Services.Machines;
using Squid.Core.Services.Publishing.Outcomes;
using Squid.Core.Services.Publishing.OwnSteps;
using Squid.Message.Models.Deployments.Snapshots;
using DeploymentEntity = Squid.Core.Persistence.Entities.Deployments.Deployment;
using ProjectEntity = Squid.Core.Persistence.Entities.Deployments.Project;
using ReleaseEntity = Squid.Core.Persistence.Entities.Deployments.Release;
using ServerTaskEntity = Squid.Core.Persistence.Entities.Deployments.ServerTask;

namespace Squid.Core.Services.Publishing.Parts;

/// <summary>Where a release would be deployed. <paramref name="DeploymentId"/> is the deployment itself once there is one.</summary>
public sealed record PartsDestination(int EnvironmentId, DeploymentTargetFinder.DeploymentMachineSelection Machines, int? DeploymentId = null);

/// <summary>
/// A release from before an app had parts knows nothing of them: deployed where they run, it starts the app's old program and leaves its workers running beside it.
/// </summary>
public interface IRunningParts : IScopedDependency
{
    /// <summary>The names of the servers where parts may run that these steps would leave alone. Empty when the steps know of parts, and for an app that never had any.</summary>
    Task<List<string>> FindLeftAloneAsync(ProjectEntity project, DeploymentProcessSnapshotDataDto steps, PartsDestination destination, CancellationToken ct);

    /// <summary>As the other, for a stored release.</summary>
    Task<List<string>> FindLeftAloneAsync(int releaseId, PartsDestination destination, CancellationToken ct);
}

public sealed class RunningParts(IRepository repository, IMachineDataProvider machines, IDeploymentSnapshotService snapshots) : IRunningParts
{
    private const int PageSize = 50;

    /// <summary>What whoever deploys such a release is told.</summary>
    public static string Describe(string version, IReadOnlyList<string> servers) => $"version {version} is from before the app had several parts, and they may still run on {string.Join(", ", servers)}. It would start beside them. Publish its files again as a new version; with an empty list of parts, the app is one program again";

    public async Task<List<string>> FindLeftAloneAsync(int releaseId, PartsDestination destination, CancellationToken ct)
    {
        var found = await (from r in repository.QueryNoTracking<ReleaseEntity>(r => r.Id == releaseId)
                           join p in repository.QueryNoTracking<ProjectEntity>() on r.ProjectId equals p.Id
                           select new { Project = p, r.ProjectDeploymentProcessSnapshotId }).FirstOrDefaultAsync(ct).ConfigureAwait(false);

        if (found == null || !HadParts(found.Project)) return [];

        return await FindLeftAloneAsync(found.Project, await StepsAsync(found.ProjectDeploymentProcessSnapshotId, ct).ConfigureAwait(false), destination, ct).ConfigureAwait(false);
    }

    public async Task<List<string>> FindLeftAloneAsync(ProjectEntity project, DeploymentProcessSnapshotDataDto steps, PartsDestination destination, CancellationToken ct)
    {
        if (!HadParts(project) || steps == null || PartsOfRelease.Of(steps) != null) return [];

        var open = await ServersAsync(steps, destination, ct).ConfigureAwait(false);
        var left = new List<string>();

        for (var page = 0; open.Count > 0; page++)
        {
            var deployments = await StartedAsync(project.Id, destination, page, ct).ConfigureAwait(false);

            foreach (var deployment in deployments) left.AddRange(await SettleAsync(open, deployment, ct).ConfigureAwait(false));

            if (deployments.Count < PageSize) break;
        }

        return left.Order(StringComparer.OrdinalIgnoreCase).ToList();
    }

    private static bool HadParts(ProjectEntity project) => PublishedProjectMarker.TryParse(project?.Json)?.Parts != null;

    // The newest deployment that knew of parts says how a server was left: takes those it answers for out of the open ones, and returns the names of those where parts may run.
    private async Task<List<string>> SettleAsync(Dictionary<int, string> open, StartedDeployment deployment, CancellationToken ct)
    {
        var concerned = DeploymentTargetFinder.ApplyMachineSelection(open.Select(m => new Persistence.Entities.Deployments.Machine { Id = m.Key, Name = m.Value }).ToList(), DeploymentTargetFinder.ParseTargetSelection(deployment.Json));

        if (concerned.Count == 0 || PartsOfRelease.Of(await StepsAsync(deployment.StepsId, ct).ConfigureAwait(false)) is not { } parts) return [];

        // One that was to take the parts away and did not come to its end changed nothing, or nobody knows what: an older one answers.
        var cleared = parts.Count > 0 ? [] : PublishOutcomeJson.Read(deployment.Outcomes).Where(o => o.Port != null && o.FailureCode == null).Select(o => o.MachineId).ToHashSet();
        var settled = concerned.Where(m => parts.Count > 0 || cleared.Contains(m.Id)).ToList();

        settled.ForEach(m => open.Remove(m.Id));

        return parts.Count > 0 ? settled.ConvertAll(m => m.Name) : [];
    }

    private async Task<Dictionary<int, string>> ServersAsync(DeploymentProcessSnapshotDataDto steps, PartsDestination destination, CancellationToken ct)
    {
        var roles = OwnStepsReader.Of(steps).SelectMany(OwnStepsReader.RolesOf).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var found = await machines.GetMachinesByFilterAsync([destination.EnvironmentId], roles, ct).ConfigureAwait(false);

        return DeploymentTargetFinder.ApplyMachineSelection(found, destination.Machines).ToDictionary(m => m.Id, m => m.Name);
    }

    // Newest first. A deployment whose task is gone counts as started: nobody can say that it was not.
    private Task<List<StartedDeployment>> StartedAsync(int projectId, PartsDestination destination, int page, CancellationToken ct)
    {
        var started = from d in repository.QueryNoTracking<DeploymentEntity>(d => d.ProjectId == projectId && d.EnvironmentId == destination.EnvironmentId && d.Id != destination.DeploymentId)
                      join r in repository.QueryNoTracking<ReleaseEntity>() on d.ReleaseId equals r.Id
                      join t in repository.QueryNoTracking<ServerTaskEntity>() on d.TaskId equals t.Id into tasks
                      from t in tasks.DefaultIfEmpty()
                      where t == null || t.StartTime != null
                      orderby (t == null ? d.CreatedDate : t.StartTime.Value) descending, d.Id descending
                      select new StartedDeployment(d.ProcessSnapshotId ?? r.ProjectDeploymentProcessSnapshotId, d.Json, t == null ? null : t.JSON);

        return started.Skip(page * PageSize).Take(PageSize).ToListAsync(ct);
    }

    private async Task<DeploymentProcessSnapshotDataDto> StepsAsync(int snapshotId, CancellationToken ct) => (await snapshots.LoadProcessSnapshotAsync(snapshotId, ct).ConfigureAwait(false)).Data;

    private sealed record StartedDeployment(int StepsId, string Json, string Outcomes);
}
