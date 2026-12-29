using Squid.Core.Persistence.Db;
using Squid.Core.Services.Deployments.Snapshots;
using Squid.Core.Services.Publishing.OwnSteps;
using Squid.Message.Models.Publishing;
using ProjectEntity = Squid.Core.Persistence.Entities.Deployments.Project;
using ReleaseEntity = Squid.Core.Persistence.Entities.Deployments.Release;

namespace Squid.Core.Services.Publishing;

/// <summary>A release from before an app kept a folder, or had a database, knows nothing of it: deployed again, for example to go back to it, it would start the app without.</summary>
public interface IKeptFilesOfRelease : IScopedDependency
{
    /// <summary>What to tell whoever deploys this release to the environment; null when nothing is left behind.</summary>
    Task<string> FindLeftBehindAsync(int releaseId, int environmentId, CancellationToken ct);
}

public sealed class KeptFilesOfRelease(IRepository repository, IPublishedProjectDataProvider publishedProjects, IDeploymentSnapshotService snapshots) : IKeptFilesOfRelease
{
    public static readonly string Variable = PlanInputVariables.Name(PlanInputNames.KeepFolder);

    public static readonly string DatabaseVariable = PlanInputVariables.Name(PlanInputNames.Database);

    public static string DescribeDatabase(string version) => $"version {version} does not start the app's database, so the app would not reach it: the app had none when it was published, or its steps were changed by hand. Publish its files again as a new version";

    public static string Describe(string version, string folder) => $"version {version} does not take along the files kept in '{folder}', so it would start without them: the app did not keep them when it was published, or its steps were changed by hand. Publish its files again as a new version";

    public async Task<string> FindLeftBehindAsync(int releaseId, int environmentId, CancellationToken ct)
    {
        var release = await (from r in repository.QueryNoTracking<ReleaseEntity>(r => r.Id == releaseId)
                             join p in repository.QueryNoTracking<ProjectEntity>() on r.ProjectId equals p.Id
                             select new { r.Version, r.ProjectDeploymentProcessSnapshotId, p.VariableSetId, p.Json }).FirstOrDefaultAsync(ct).ConfigureAwait(false);

        if (release == null || PublishedProjectMarker.TryParse(release.Json) == null) return null;

        var folder = await publishedProjects.FindEnvironmentVariableValueAsync(release.VariableSetId, Variable, environmentId, ct).ConfigureAwait(false);

        var database = await publishedProjects.FindEnvironmentVariableValueAsync(release.VariableSetId, DatabaseVariable, environmentId, ct).ConfigureAwait(false);

        if (string.IsNullOrEmpty(folder) && string.IsNullOrEmpty(database)) return null;

        var steps = await snapshots.LoadProcessSnapshotAsync(release.ProjectDeploymentProcessSnapshotId, ct).ConfigureAwait(false);

        if (!string.IsNullOrEmpty(folder) && !OwnStepsReview.Mention(steps.Data, Variable)) return Describe(release.Version, folder);

        return string.IsNullOrEmpty(database) || OwnStepsReview.Mention(steps.Data, DatabaseVariable) ? null : DescribeDatabase(release.Version);
    }
}
