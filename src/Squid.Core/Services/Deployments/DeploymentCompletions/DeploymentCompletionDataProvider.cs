using Squid.Core.Persistence.Db;
using Squid.Core.Persistence.Entities.Deployments;
using Squid.Core.Services.Deployments.Rollback;
using Squid.Core.Services.Deployments.ServerTask;
// 'Release' alone binds to the sibling Services.Deployments.Release namespace
// from this file's scope, so alias the entity explicitly for the journal join.
using ReleaseEntity = Squid.Core.Persistence.Entities.Deployments.Release;

namespace Squid.Core.Services.Deployments.DeploymentCompletions;

public interface IDeploymentCompletionDataProvider : IScopedDependency
{
    Task AddDeploymentCompletionAsync(DeploymentCompletion completion, bool forceSave = true, CancellationToken cancellationToken = default);

    /// <summary>Stops tracking a completion whose insert was rolled back, so a later SaveChanges on the same scoped context cannot replay it.</summary>
    void Detach(DeploymentCompletion completion);

    Task<List<DeploymentCompletion>> GetDeploymentCompletionsByDeploymentIdAsync(int deploymentId, CancellationToken cancellationToken = default);

    Task<List<int>> GetCurrentlyDeployedReleaseIdsAsync(int? projectId, CancellationToken cancellationToken);

    Task<List<DeploymentCompletion>> GetLatestSuccessfulCompletionsAsync(int? projectId = null, CancellationToken cancellationToken = default);

    /// <summary>
    /// PR-12 — successful deployments of releases to a single environment,
    /// newest-first, as the rollback journal. Joins the completion journal to
    /// <see cref="Deployment"/> (for project/environment/release) and
    /// <see cref="Release"/> (for the version string). Ordered by
    /// <see cref="DeploymentCompletion.CompletedTime"/> descending so
    /// <see cref="RollbackTargetSelector"/> can pick the prior distinct release.
    /// </summary>
    Task<List<RollbackReleaseHistoryEntry>> GetSuccessfulReleaseHistoryAsync(int projectId, int environmentId, CancellationToken cancellationToken = default);

    Task DeleteByDeploymentIdsAsync(List<int> deploymentIds, CancellationToken cancellationToken = default);
}

public class DeploymentCompletionDataProvider(IRepository repository, IUnitOfWork unitOfWork) : IDeploymentCompletionDataProvider
{
    public async Task AddDeploymentCompletionAsync(DeploymentCompletion completion, bool forceSave = true, CancellationToken cancellationToken = default)
    {
        await repository.InsertAsync(completion, cancellationToken).ConfigureAwait(false);

        if (forceSave) await unitOfWork.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
    }

    public void Detach(DeploymentCompletion completion) => repository.Detach(completion);

    public async Task<List<DeploymentCompletion>> GetDeploymentCompletionsByDeploymentIdAsync(int deploymentId, CancellationToken cancellationToken = default)
    {
        return await repository.QueryNoTracking<DeploymentCompletion>(dc => dc.DeploymentId == deploymentId)
            .ToListAsync(cancellationToken).ConfigureAwait(false);
    }

    private sealed class Success
    {
        public int ProjectId { get; init; }
        public int EnvironmentId { get; init; }
        public int ReleaseId { get; init; }
        public string Version { get; init; }
        public int DeploymentId { get; init; }
        public DateTimeOffset CompletedTime { get; init; }
        public int CompletionId { get; init; }
    }

    private IQueryable<Success> SuccessfulDeployments(int? projectId)
    {
        return from completion in repository.QueryNoTracking<DeploymentCompletion>(c => c.State == TaskState.Success)
               join deployment in repository.QueryNoTracking<Deployment>() on completion.DeploymentId equals deployment.Id
               join release in repository.QueryNoTracking<ReleaseEntity>() on deployment.ReleaseId equals release.Id
               where (!projectId.HasValue || deployment.ProjectId == projectId.Value)
                     && release.ProjectId == deployment.ProjectId && release.SpaceId == deployment.SpaceId
               select new Success
               {
                   ProjectId = deployment.ProjectId, EnvironmentId = deployment.EnvironmentId, ReleaseId = release.Id,
                   Version = release.Version, DeploymentId = deployment.Id, CompletedTime = completion.CompletedTime, CompletionId = completion.Id
               };
    }

    public async Task<List<int>> GetCurrentlyDeployedReleaseIdsAsync(int? projectId, CancellationToken cancellationToken)
    {
        var current = await SuccessfulDeployments(projectId).GroupBy(x => new { x.ProjectId, x.EnvironmentId })
            .Select(g => g.OrderByDescending(x => x.CompletedTime).ThenByDescending(x => x.CompletionId).First())
            .ToListAsync(cancellationToken).ConfigureAwait(false);
        return current.Select(x => x.ReleaseId).Distinct().ToList();
    }

    public async Task<List<DeploymentCompletion>> GetLatestSuccessfulCompletionsAsync(int? projectId = null, CancellationToken cancellationToken = default)
    {
        var query = repository.QueryNoTracking<DeploymentCompletion>(dc => dc.State == TaskState.Success);

        if (projectId.HasValue)
        {
            // 需要通过Deployment表关联来过滤ProjectId
            query = from completion in query
                    join deployment in repository.QueryNoTracking<Deployment>()
                        on completion.DeploymentId equals deployment.Id
                    where deployment.ProjectId == projectId.Value
                    select completion;
        }

        // Lifecycle progression needs the success history of every deployment, including superseded releases.
        var latestCompletions = await query
            .GroupBy(dc => new { dc.DeploymentId })
            .Select(g => g.OrderByDescending(dc => dc.CompletedTime).First())
            .ToListAsync(cancellationToken).ConfigureAwait(false);

        return latestCompletions;
    }

    public async Task<List<RollbackReleaseHistoryEntry>> GetSuccessfulReleaseHistoryAsync(int projectId, int environmentId, CancellationToken cancellationToken = default)
    {
        var query = SuccessfulDeployments(projectId).Where(d => d.EnvironmentId == environmentId)
            .OrderByDescending(d => d.CompletedTime).ThenByDescending(d => d.CompletionId)
            .Select(d => new RollbackReleaseHistoryEntry(d.ReleaseId, d.Version, d.DeploymentId, d.CompletedTime));

        return await query.ToListAsync(cancellationToken).ConfigureAwait(false);
    }

    public async Task DeleteByDeploymentIdsAsync(List<int> deploymentIds, CancellationToken cancellationToken = default)
    {
        if (deploymentIds == null || deploymentIds.Count == 0) return;

        var completions = await repository.Query<DeploymentCompletion>(dc => deploymentIds.Contains(dc.DeploymentId))
            .ToListAsync(cancellationToken).ConfigureAwait(false);

        await repository.DeleteAllAsync(completions, cancellationToken).ConfigureAwait(false);
        await unitOfWork.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
    }
}
