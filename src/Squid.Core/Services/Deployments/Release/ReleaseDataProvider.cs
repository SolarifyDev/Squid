using Squid.Core.Persistence.Db;
using Squid.Core.Services.Authorization.Scopes;

namespace Squid.Core.Services.Deployments.Release;

public interface IReleaseDataProvider : IScopedDependency
{
    Task CreateReleaseAsync(Persistence.Entities.Deployments.Release release, bool forceSave = false, CancellationToken cancellationToken = default);

    Task UpdateReleaseAsync(Persistence.Entities.Deployments.Release release, bool forceSave = false, CancellationToken cancellationToken = default);

    Task DeleteReleaseAsync(Persistence.Entities.Deployments.Release release, bool forceSave = false, CancellationToken cancellationToken = default);

    Task<Persistence.Entities.Deployments.Release> GetReleaseByIdAsync(int releaseId, CancellationToken cancellationToken = default);

    Task<(int, List<Persistence.Entities.Deployments.Release>)> GetReleasesAsync(int pageIndex, int pageSize, int projectId, int? channelId = null, CancellationToken cancellationToken = default);

    Task<List<int>> GetReleaseIdsByDeploymentIdsAsync(List<int> deploymentIds, CancellationToken cancellationToken = default);

    Task<Persistence.Entities.Deployments.Release> GetReleaseByVersionAsync(int projectId, int channelId, string version, CancellationToken cancellationToken = default);
}

public class ReleaseDataProvider : IReleaseDataProvider
{
    private readonly IRepository _repository;
    private readonly IUnitOfWork _unitOfWork;
    private readonly IResourceScopeFilter _scopeFilter;

    public ReleaseDataProvider(IRepository repository, IUnitOfWork unitOfWork, IResourceScopeFilter scopeFilter)
    {
        _scopeFilter = scopeFilter;
        _repository = repository;
        _unitOfWork = unitOfWork;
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

    public async Task<(int, List<Persistence.Entities.Deployments.Release>)> GetReleasesAsync(int pageIndex, int pageSize, int projectId, int? channelId = null, CancellationToken cancellationToken = default)
    {
        var query = _repository.Query<Persistence.Entities.Deployments.Release>();

        if (channelId.HasValue)
            query = query.Where(x => x.ChannelId == channelId.Value);

        query = query.Where(x => x.ProjectId == projectId);

        query = await _scopeFilter.RestrictAsync(query, cancellationToken).ConfigureAwait(false);

        var count = await query.CountAsync(cancellationToken).ConfigureAwait(false);

        query = query.OrderByDescending(x => x.CreatedDate).Skip((pageIndex - 1) * pageSize).Take(pageSize);

        return (count, await query.ToListAsync(cancellationToken).ConfigureAwait(false));
    }

    public async Task<Persistence.Entities.Deployments.Release> GetReleaseByVersionAsync(int projectId, int channelId, string version, CancellationToken cancellationToken = default)
    {
        return await _repository.FirstOrDefaultAsync<Persistence.Entities.Deployments.Release>(
            x => x.ProjectId == projectId && x.ChannelId == channelId && x.Version == version, cancellationToken).ConfigureAwait(false);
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
