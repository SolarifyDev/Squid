using Squid.Core.Persistence.Db;
using Squid.Core.Persistence.Entities.Deployments;
using Squid.Message.Response;

namespace Squid.Core.Services.TargetTags;

public interface ITargetTagDataProvider : IScopedDependency
{
    Task AddAsync(TargetTag tag, bool forceSave = true, CancellationToken cancellationToken = default);

    Task DeleteAsync(List<TargetTag> tags, bool forceSave = true, CancellationToken cancellationToken = default);

    Task<List<TargetTag>> GetAllAsync(CancellationToken cancellationToken = default);

    Task<PagedResult<TargetTag>> GetPageAsync(int skip, int take, CancellationToken cancellationToken = default);

    Task<PagedResult<TargetTag>> GetSpacePageAsync(int spaceId, int skip, int take, CancellationToken cancellationToken = default);

    Task<TargetTag> GetByIdInSpaceAsync(int id, int spaceId, CancellationToken cancellationToken = default);

    Task<List<TargetTag>> GetByIdsAsync(List<int> ids, CancellationToken cancellationToken = default);

    Task<TargetTag> GetByNameAsync(string name, CancellationToken cancellationToken = default);
}

public class TargetTagDataProvider(IUnitOfWork unitOfWork, IRepository repository) : ITargetTagDataProvider
{
    public async Task AddAsync(TargetTag tag, bool forceSave = true, CancellationToken cancellationToken = default)
    {
        await repository.InsertAsync(tag, cancellationToken).ConfigureAwait(false);

        if (forceSave) await unitOfWork.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
    }

    public async Task DeleteAsync(List<TargetTag> tags, bool forceSave = true, CancellationToken cancellationToken = default)
    {
        await repository.DeleteAllAsync(tags, cancellationToken).ConfigureAwait(false);

        if (forceSave) await unitOfWork.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
    }

    public async Task<List<TargetTag>> GetAllAsync(CancellationToken cancellationToken = default)
    {
        return await repository.Query<TargetTag>()
            .OrderBy(t => t.Name)
            .ToListAsync(cancellationToken)
            .ConfigureAwait(false);
    }

    public async Task<PagedResult<TargetTag>> GetPageAsync(int skip, int take, CancellationToken cancellationToken = default)
    {
        var query = repository.Query<TargetTag>();

        var totalCount = await query.CountAsync(cancellationToken).ConfigureAwait(false);
        var items = await query.OrderBy(t => t.Name).ThenBy(t => t.Id).Skip(skip).Take(take).ToListAsync(cancellationToken).ConfigureAwait(false);

        return new PagedResult<TargetTag> { Items = items, TotalCount = totalCount };
    }

    public async Task<PagedResult<TargetTag>> GetSpacePageAsync(int spaceId, int skip, int take, CancellationToken cancellationToken = default)
    {
        var query = repository.Query<TargetTag>(t => t.SpaceId == spaceId);

        var totalCount = await query.CountAsync(cancellationToken).ConfigureAwait(false);
        var items = await query.OrderBy(t => t.Name).ThenBy(t => t.Id).Skip(skip).Take(take).ToListAsync(cancellationToken).ConfigureAwait(false);

        return new PagedResult<TargetTag> { Items = items, TotalCount = totalCount };
    }

    public async Task<TargetTag> GetByIdInSpaceAsync(int id, int spaceId, CancellationToken cancellationToken = default)
    {
        return await repository.Query<TargetTag>(t => t.Id == id && t.SpaceId == spaceId).FirstOrDefaultAsync(cancellationToken).ConfigureAwait(false);
    }

    public async Task<List<TargetTag>> GetByIdsAsync(List<int> ids, CancellationToken cancellationToken = default)
    {
        return await repository.Query<TargetTag>(t => ids.Contains(t.Id))
            .ToListAsync(cancellationToken)
            .ConfigureAwait(false);
    }

    public async Task<TargetTag> GetByNameAsync(string name, CancellationToken cancellationToken = default)
    {
        return await repository.Query<TargetTag>(t => t.Name == name)
            .FirstOrDefaultAsync(cancellationToken)
            .ConfigureAwait(false);
    }
}
