using Squid.Core.Persistence.Entities.Deployments;
using Squid.Core.Services.OctopusImport.Octopus;
using Squid.Core.Services.OctopusImport.SourceMap;
using Squid.Core.Persistence.Db;
using Squid.Core.Services.Authorization.Scopes;
using Squid.Message.Requests.Deployments.Release;
using Squid.Message.Response;

namespace Squid.Core.Services.Deployments.Release;

public interface IReleaseDataProvider : IScopedDependency
{
    Task PopulateDeploymentSummaryAsync(ReleaseDetailDto detail, CancellationToken ct);

    Task CreateReleaseAsync(Persistence.Entities.Deployments.Release release, bool forceSave = false, CancellationToken cancellationToken = default);

    Task UpdateReleaseAsync(Persistence.Entities.Deployments.Release release, bool forceSave = false, CancellationToken cancellationToken = default);

    Task DeleteReleaseAsync(Persistence.Entities.Deployments.Release release, bool forceSave = false, CancellationToken cancellationToken = default);

    Task<Persistence.Entities.Deployments.Release> GetReleaseByIdAsync(int releaseId, CancellationToken cancellationToken = default);

    /// <summary>The versions of all of the project's releases, those the caller may not see too: for finding one that is free, not for an answer.</summary>
    Task<List<string>> GetVersionsAsync(int projectId, CancellationToken cancellationToken = default);

    Task<(int, List<Persistence.Entities.Deployments.Release>)> GetReleasesAsync(int pageIndex, int pageSize, int projectId, int? channelId = null, CancellationToken cancellationToken = default);

    Task<PagedResult<Persistence.Entities.Deployments.Release>> GetReleasePageAsync(ListReleasesRequest request, CancellationToken cancellationToken = default);

    /// <summary>The releases of one project whose version is <paramref name="version"/> (trimmed, ordinal ignoring case), one per channel, narrowed to the caller's scope.</summary>
    Task<List<Persistence.Entities.Deployments.Release>> GetReleasesOfVersionAsync(int projectId, string version, CancellationToken cancellationToken = default);

    Task<List<int>> GetReleaseIdsByDeploymentIdsAsync(List<int> deploymentIds, CancellationToken cancellationToken = default);

    Task<Persistence.Entities.Deployments.Release> GetReleaseByVersionAsync(int projectId, int channelId, string version, CancellationToken cancellationToken = default);
}

public class ReleaseDataProvider : IReleaseDataProvider
{
    private readonly IRepository _repository;
    private readonly IUnitOfWork _unitOfWork;
    private readonly IResourceScopeFilter _scopeFilter;
    private readonly IReleaseDeploymentAccess _deploymentAccess;

    public ReleaseDataProvider(IRepository repository, IUnitOfWork unitOfWork, IResourceScopeFilter scopeFilter, IReleaseDeploymentAccess deploymentAccess)
    {
        _deploymentAccess = deploymentAccess;
        _scopeFilter = scopeFilter;
        _repository = repository;
        _unitOfWork = unitOfWork;
    }

    public async Task PopulateDeploymentSummaryAsync(ReleaseDetailDto detail, CancellationToken ct)
    {
        var deployments = await _repository.QueryNoTracking<Deployment>(d => d.ReleaseId == detail.Id)
            .Select(d => new Deployment { Id = d.Id, SpaceId = d.SpaceId, ProjectId = d.ProjectId, EnvironmentId = d.EnvironmentId, TaskId = d.TaskId })
            .ToListAsync(ct).ConfigureAwait(false);
        var access = await _deploymentAccess.CheckAsync(detail.SpaceId, detail.ProjectId, deployments, ct).ConfigureAwait(false);
        detail.CanDelete = false;
        detail.DeploymentEnvironments = [];
        detail.HasHiddenEnvironments = true;
        if (!access.CanView) return;

        var ids = deployments.Select(d => d.EnvironmentId).Distinct().ToList();
        var environments = await _scopeFilter.RestrictAsync(_repository.QueryNoTracking<Persistence.Entities.Deployments.Environment>(e => e.SpaceId == detail.SpaceId && ids.Contains(e.Id)), ct).ConfigureAwait(false);
        detail.DeploymentEnvironments = await environments.OrderBy(e => e.Name).Select(e => e.Name).ToListAsync(ct).ConfigureAwait(false);
        if (detail.DeploymentEnvironments.Count != ids.Count) return;

        detail.HasHiddenEnvironments = false;
        detail.DeploymentCount = deployments.Count;
        if (!access.CanDelete)
        {
            detail.DeletionBlockedReason = "You do not have permission to delete this release and its history.";
            return;
        }

        if (deployments.Count == 0)
        {
            var mappings = _repository.QueryNoTracking<OctopusImportSourceMap>(m => m.SpaceId == detail.SpaceId);
            detail.IsImportedRelease = await OctopusImportSourceMapQueries.CreatedDestinationIds(mappings, OctopusResourceKind.Release)
                .AnyAsync(id => id == detail.Id, ct).ConfigureAwait(false);
        }
        else
            detail.DeletionBlockedReason = await _deploymentAccess.DeletionBlockAsync(detail.SpaceId, detail.ProjectId, detail.Id, deployments, ct).ConfigureAwait(false);

        detail.CanDelete = detail.DeletionBlockedReason == null;
        detail.DeploymentVersion = ReleaseDeploymentAccess.Version(detail.Id, deployments.Select(d => d.Id));
    }

    public async Task CreateReleaseAsync(Persistence.Entities.Deployments.Release release, bool forceSave = false, CancellationToken cancellationToken = default)
    {
        await _repository.InsertAsync(release, cancellationToken).ConfigureAwait(false);
        if (forceSave) await _unitOfWork.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
    }

    public async Task UpdateReleaseAsync(Persistence.Entities.Deployments.Release release, bool forceSave = false, CancellationToken cancellationToken = default)
    {
        await _repository.UpdateAsync(release, cancellationToken).ConfigureAwait(false);
        if (forceSave) await _unitOfWork.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
    }

    public async Task DeleteReleaseAsync(Persistence.Entities.Deployments.Release release, bool forceSave = false, CancellationToken cancellationToken = default)
    {
        await _repository.DeleteAsync(release, cancellationToken).ConfigureAwait(false);
        if (forceSave) await _unitOfWork.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
    }

    public async Task<Persistence.Entities.Deployments.Release> GetReleaseByIdAsync(int releaseId, CancellationToken cancellationToken = default)
    {
        return await _repository.GetByIdAsync<Persistence.Entities.Deployments.Release>(releaseId, cancellationToken).ConfigureAwait(false);
    }

    public async Task<List<string>> GetVersionsAsync(int projectId, CancellationToken cancellationToken = default)
    {
        return await _repository.QueryNoTracking<Persistence.Entities.Deployments.Release>(x => x.ProjectId == projectId).Select(x => x.Version).ToListAsync(cancellationToken).ConfigureAwait(false);
    }

    public async Task<(int, List<Persistence.Entities.Deployments.Release>)> GetReleasesAsync(int pageIndex, int pageSize, int projectId, int? channelId = null, CancellationToken cancellationToken = default)
    {
        var query = await BuildListQueryAsync(projectId, channelId, cancellationToken).ConfigureAwait(false);

        var count = await query.CountAsync(cancellationToken).ConfigureAwait(false);

        query = query.OrderByDescending(x => x.CreatedDate).Skip((pageIndex - 1) * pageSize).Take(pageSize);

        return (count, await query.ToListAsync(cancellationToken).ConfigureAwait(false));
    }

    public async Task<PagedResult<Persistence.Entities.Deployments.Release>> GetReleasePageAsync(ListReleasesRequest request, CancellationToken cancellationToken = default)
    {
        var query = await BuildListQueryAsync(request.ProjectId, request.ChannelId, cancellationToken).ConfigureAwait(false);

        query = query.Where(x => x.SpaceId == request.SpaceId);

        if (!string.IsNullOrWhiteSpace(request.Version)) query = query.Where(x => x.Version == request.Version.Trim());

        var totalCount = await query.CountAsync(cancellationToken).ConfigureAwait(false);
        var items = await query.OrderByDescending(x => x.CreatedDate).ThenByDescending(x => x.Id).Skip(request.Skip).Take(request.Take).ToListAsync(cancellationToken).ConfigureAwait(false);

        return new PagedResult<Persistence.Entities.Deployments.Release> { Items = items, TotalCount = totalCount };
    }

    // The project, channel and role-scope filters every release list shares; each list adds only its own space, ordering and paging.
    private async Task<IQueryable<Persistence.Entities.Deployments.Release>> BuildListQueryAsync(int projectId, int? channelId, CancellationToken cancellationToken)
    {
        var query = _repository.Query<Persistence.Entities.Deployments.Release>();

        if (channelId.HasValue)
            query = query.Where(x => x.ChannelId == channelId.Value);

        query = query.Where(x => x.ProjectId == projectId);

        return await _scopeFilter.RestrictAsync(query, cancellationToken).ConfigureAwait(false);
    }

    public async Task<Persistence.Entities.Deployments.Release> GetReleaseByVersionAsync(int projectId, int channelId, string version, CancellationToken cancellationToken = default)
    {
        return await _repository.FirstOrDefaultAsync<Persistence.Entities.Deployments.Release>(
            x => x.ProjectId == projectId && x.ChannelId == channelId && x.Version == version, cancellationToken).ConfigureAwait(false);
    }

    public async Task<List<Persistence.Entities.Deployments.Release>> GetReleasesOfVersionAsync(int projectId, string version, CancellationToken cancellationToken = default)
    {
        var wanted = version.Trim();
        var query = await BuildListQueryAsync(projectId, null, cancellationToken).ConfigureAwait(false);

        var candidates = await query.Where(x => x.Version.ToLower() == wanted.ToLower()).OrderBy(x => x.Id).ToListAsync(cancellationToken).ConfigureAwait(false);

        return candidates.Where(x => string.Equals(x.Version?.Trim(), wanted, StringComparison.OrdinalIgnoreCase)).ToList();
    }

    public async Task<List<int>> GetReleaseIdsByDeploymentIdsAsync(List<int> deploymentIds, CancellationToken cancellationToken = default)
    {
        var releaseIds = await (
            from d in _repository.QueryNoTracking<Persistence.Entities.Deployments.Deployment>(x => deploymentIds.Contains(x.Id))
            select d.ReleaseId
        ).Distinct().ToListAsync(cancellationToken).ConfigureAwait(false);

        return releaseIds;
    }
}
