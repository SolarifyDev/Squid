using Squid.Core.Persistence.Db;
using Squid.Core.Persistence.Entities.Deployments;
using Squid.Core.Services.Authorization.Scopes;
using Squid.Message.Enums;
using Squid.Message.Response;

namespace Squid.Core.Services.Deployments.Process;

public interface IDeploymentProcessDataProvider : IScopedDependency
{
    Task AddDeploymentProcessAsync(DeploymentProcess process, bool forceSave = true, CancellationToken cancellationToken = default);
    
    Task UpdateDeploymentProcessAsync(DeploymentProcess process, bool forceSave = true, CancellationToken cancellationToken = default);
    
    Task DeleteDeploymentProcessAsync(DeploymentProcess process, bool forceSave = true, CancellationToken cancellationToken = default);
    
    Task<DeploymentProcess> GetDeploymentProcessByIdAsync(int id, CancellationToken cancellationToken = default);
    
    Task<(int count, List<DeploymentProcess>)> GetDeploymentProcessPagingAsync(int? spaceId = null, int? projectId = null, int? pageIndex = null, int? pageSize = null, CancellationToken cancellationToken = default);
    
    Task<PagedResult<DeploymentProcess>> GetDeploymentProcessPageAsync(int spaceId, int? projectId, int skip, int take, CancellationToken cancellationToken = default);

    Task<int> GetNextVersionAsync(int projectId, CancellationToken cancellationToken = default);
}

public class DeploymentProcessDataProvider : IDeploymentProcessDataProvider
{
    private readonly IRepository _repository;
    private readonly IUnitOfWork _unitOfWork;
    private readonly IResourceScopeFilter _scopeFilter;

    public DeploymentProcessDataProvider(IRepository repository, IUnitOfWork unitOfWork, IResourceScopeFilter scopeFilter)
    {
        _scopeFilter = scopeFilter;
        _repository = repository;
        _unitOfWork = unitOfWork;
    }

    public async Task AddDeploymentProcessAsync(DeploymentProcess process, bool forceSave = true, CancellationToken cancellationToken = default)
    {
        await _repository.InsertAsync(process, cancellationToken).ConfigureAwait(false);

        if (forceSave) await _unitOfWork.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
    }

    public async Task UpdateDeploymentProcessAsync(DeploymentProcess process, bool forceSave = true, CancellationToken cancellationToken = default)
    {
        await _repository.UpdateAsync(process, cancellationToken).ConfigureAwait(false);

        if (forceSave) await _unitOfWork.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
    }

    public async Task DeleteDeploymentProcessAsync(DeploymentProcess process, bool forceSave = true, CancellationToken cancellationToken = default)
    {
        await _repository.DeleteAsync(process, cancellationToken).ConfigureAwait(false);

        if (forceSave) await _unitOfWork.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
    }

    public async Task<DeploymentProcess> GetDeploymentProcessByIdAsync(int id, CancellationToken cancellationToken = default)
    {
        return await _repository.Query<DeploymentProcess>(x => x.Id == id)
            .FirstOrDefaultAsync(cancellationToken).ConfigureAwait(false);
    }


    public async Task<(int count, List<DeploymentProcess>)> GetDeploymentProcessPagingAsync(int? spaceId = null, int? projectId = null, int? pageIndex = null, int? pageSize = null, CancellationToken cancellationToken = default)
    {
        var query = await BuildListQueryAsync(spaceId, projectId, cancellationToken).ConfigureAwait(false);

        var count = await query.CountAsync(cancellationToken).ConfigureAwait(false);

        if (pageIndex.HasValue && pageSize.HasValue)
            query = query.Skip((pageIndex.Value - 1) * pageSize.Value).Take(pageSize.Value);

        var results = await query
            .OrderByDescending(p => p.Version)
            .ThenByDescending(p => p.LastModifiedDate)
            .ToListAsync(cancellationToken).ConfigureAwait(false);

        return (count, results);
    }

    public async Task<PagedResult<DeploymentProcess>> GetDeploymentProcessPageAsync(int spaceId, int? projectId, int skip, int take, CancellationToken cancellationToken = default)
    {
        var query = await BuildListQueryAsync(spaceId, projectId, cancellationToken).ConfigureAwait(false);

        var totalCount = await query.CountAsync(cancellationToken).ConfigureAwait(false);
        var items = await query.OrderByDescending(p => p.Version).ThenByDescending(p => p.LastModifiedDate).ThenByDescending(p => p.Id).Skip(skip).Take(take).ToListAsync(cancellationToken).ConfigureAwait(false);

        return new PagedResult<DeploymentProcess> { Items = items, TotalCount = totalCount };
    }

    // Both deployment process lists exclude Runbook drafts before counting and paging.
    private async Task<IQueryable<DeploymentProcess>> BuildListQueryAsync(int? spaceId, int? projectId, CancellationToken cancellationToken)
    {
        var query = _repository.Query<DeploymentProcess>()
            .Where(p => p.ProcessKind == DeploymentProcessKind.ProjectDeployment && p.OwnerId == null);

        if (spaceId.HasValue)
            query = query.Where(p => p.SpaceId == spaceId.Value);

        if (projectId.HasValue)
            query = query.Where(p => p.ProjectId == projectId.Value);

        return await _scopeFilter.RestrictAsync(query, cancellationToken).ConfigureAwait(false);
    }

    public async Task<int> GetNextVersionAsync(int projectId, CancellationToken cancellationToken = default)
    {
        var maxVersion = await _repository.Query<DeploymentProcess>(
                p => p.ProjectId == projectId
                     && p.ProcessKind == DeploymentProcessKind.ProjectDeployment
                     && p.OwnerId == null)
            .Select(p => (int?)p.Version)
            .MaxAsync(cancellationToken).ConfigureAwait(false);

        return (maxVersion ?? 0) + 1;
    }
}
