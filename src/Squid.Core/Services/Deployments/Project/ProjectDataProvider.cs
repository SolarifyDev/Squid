using Squid.Core.Persistence.Db;
using Squid.Core.Services.Authorization.Scopes;
using Squid.Message.Response;

namespace Squid.Core.Services.Deployments.Project;

public interface IProjectDataProvider : IScopedDependency
{
    Task<Persistence.Entities.Deployments.Project> GetProjectByIdAsync(int projectId, CancellationToken cancellationToken = default);

    Task AddProjectAsync(Persistence.Entities.Deployments.Project project, bool forceSave = true, CancellationToken cancellationToken = default);

    Task UpdateProjectAsync(Persistence.Entities.Deployments.Project project, bool forceSave = true, CancellationToken cancellationToken = default);

    Task DeleteProjectsAsync(List<Persistence.Entities.Deployments.Project> projects, bool forceSave = true, CancellationToken cancellationToken = default);

    Task<(int Count, List<Persistence.Entities.Deployments.Project> Projects)> GetProjectPagingAsync(int? spaceId = null, int? pageIndex = null, int? pageSize = null, string keyword = null, CancellationToken cancellationToken = default);

    Task<PagedResult<Persistence.Entities.Deployments.Project>> GetProjectPageAsync(int spaceId, string keyword, int skip, int take, CancellationToken cancellationToken = default);

    Task<List<Persistence.Entities.Deployments.Project>> GetProjectsAsync(List<int> ids, CancellationToken cancellationToken = default);

    Task<List<Persistence.Entities.Deployments.Project>> GetAllProjectsAsync(int? spaceId = null, CancellationToken cancellationToken = default);
}

public class ProjectDataProvider : IProjectDataProvider
{
    private readonly IRepository _repository;
    private readonly IUnitOfWork _unitOfWork;
    private readonly IResourceScopeFilter _scopeFilter;

    public ProjectDataProvider(IRepository repository, IUnitOfWork unitOfWork, IResourceScopeFilter scopeFilter)
    {
        _scopeFilter = scopeFilter;
        _repository = repository;
        _unitOfWork = unitOfWork;
    }

    public async Task<Persistence.Entities.Deployments.Project> GetProjectByIdAsync(int projectId, CancellationToken cancellationToken = default)
    {
        return await _repository.GetByIdAsync<Persistence.Entities.Deployments.Project>(projectId, cancellationToken: cancellationToken).ConfigureAwait(false);
    }

    public async Task AddProjectAsync(Persistence.Entities.Deployments.Project project, bool forceSave = true, CancellationToken cancellationToken = default)
    {
        await _repository.InsertAsync(project, cancellationToken).ConfigureAwait(false);

        if (forceSave) await _unitOfWork.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
    }

    public async Task UpdateProjectAsync(Persistence.Entities.Deployments.Project project, bool forceSave = true, CancellationToken cancellationToken = default)
    {
        await _repository.UpdateAsync(project, cancellationToken).ConfigureAwait(false);

        if (forceSave) await _unitOfWork.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
    }

    public async Task DeleteProjectsAsync(List<Persistence.Entities.Deployments.Project> projects, bool forceSave = true, CancellationToken cancellationToken = default)
    {
        await _repository.DeleteAllAsync(projects, cancellationToken).ConfigureAwait(false);

        if (forceSave) await _unitOfWork.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
    }

    public async Task<(int Count, List<Persistence.Entities.Deployments.Project> Projects)> GetProjectPagingAsync(int? spaceId = null, int? pageIndex = null, int? pageSize = null, string keyword = null, CancellationToken cancellationToken = default)
    {
        var query = await BuildListQueryAsync(spaceId, keyword, cancellationToken).ConfigureAwait(false);

        var count = await query.CountAsync(cancellationToken).ConfigureAwait(false);

        if (pageIndex.HasValue && pageSize.HasValue)
            query = query.Skip((pageIndex.Value - 1) * pageSize.Value).Take(pageSize.Value);

        return (count, await query.ToListAsync(cancellationToken).ConfigureAwait(false));
    }

    public async Task<PagedResult<Persistence.Entities.Deployments.Project>> GetProjectPageAsync(int spaceId, string keyword, int skip, int take, CancellationToken cancellationToken = default)
    {
        var query = await BuildListQueryAsync(spaceId, keyword, cancellationToken).ConfigureAwait(false);

        var totalCount = await query.CountAsync(cancellationToken).ConfigureAwait(false);
        var items = await query.OrderBy(p => p.Name).ThenBy(p => p.Id).Skip(skip).Take(take).ToListAsync(cancellationToken).ConfigureAwait(false);

        return new PagedResult<Persistence.Entities.Deployments.Project> { Items = items, TotalCount = totalCount };
    }

    // The space, keyword and role-scope filters every project list shares; each list adds only its own ordering and paging.
    private async Task<IQueryable<Persistence.Entities.Deployments.Project>> BuildListQueryAsync(int? spaceId, string keyword, CancellationToken cancellationToken)
    {
        var query = _repository.Query<Persistence.Entities.Deployments.Project>();

        if (spaceId.HasValue)
            query = query.Where(p => p.SpaceId == spaceId.Value);

        if (!string.IsNullOrWhiteSpace(keyword))
            query = query.Where(p => p.Name.Contains(keyword) || p.Slug.Contains(keyword));

        return await _scopeFilter.RestrictAsync(query, cancellationToken).ConfigureAwait(false);
    }

    public async Task<List<Persistence.Entities.Deployments.Project>> GetProjectsAsync(List<int> ids, CancellationToken cancellationToken = default)
    {
        return await _repository.Query<Persistence.Entities.Deployments.Project>()
            .Where(p => ids.Contains(p.Id))
            .ToListAsync(cancellationToken)
            .ConfigureAwait(false);
    }

    public async Task<List<Persistence.Entities.Deployments.Project>> GetAllProjectsAsync(int? spaceId = null, CancellationToken cancellationToken = default)
    {
        var query = _repository.Query<Persistence.Entities.Deployments.Project>();

        if (spaceId.HasValue)
            query = query.Where(p => p.SpaceId == spaceId.Value);

        return await query.ToListAsync(cancellationToken).ConfigureAwait(false);
    }
}
