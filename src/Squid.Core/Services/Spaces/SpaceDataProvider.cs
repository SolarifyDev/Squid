using Squid.Core.Persistence.Db;
using Squid.Core.Persistence.Entities.Deployments;
using Squid.Message.Response;

namespace Squid.Core.Services.Spaces;

public interface ISpaceDataProvider : IScopedDependency
{
    Task<Space> GetByIdAsync(int id, CancellationToken ct = default);
    Task<List<Space>> GetAllAsync(CancellationToken ct = default);
    Task<PagedResult<Space>> GetPageAsync(int skip, int take, CancellationToken ct = default);
    Task AddAsync(Space space, bool forceSave = true, CancellationToken ct = default);
    Task UpdateAsync(Space space, bool forceSave = true, CancellationToken ct = default);
    Task DeleteAsync(Space space, bool forceSave = true, CancellationToken ct = default);
}

public class SpaceDataProvider(IUnitOfWork unitOfWork, IRepository repository) : ISpaceDataProvider
{
    public async Task<Space> GetByIdAsync(int id, CancellationToken ct = default)
    {
        return await repository.GetByIdAsync<Space>(id, ct).ConfigureAwait(false);
    }

    public async Task<List<Space>> GetAllAsync(CancellationToken ct = default)
    {
        return await repository.Query<Space>().ToListAsync(ct).ConfigureAwait(false);
    }

    public async Task<PagedResult<Space>> GetPageAsync(int skip, int take, CancellationToken ct = default)
    {
        var query = repository.Query<Space>();

        var totalCount = await query.CountAsync(ct).ConfigureAwait(false);
        var items = await query.OrderBy(s => s.Id).Skip(skip).Take(take).ToListAsync(ct).ConfigureAwait(false);

        return new PagedResult<Space> { Items = items, TotalCount = totalCount };
    }

    public async Task AddAsync(Space space, bool forceSave = true, CancellationToken ct = default)
    {
        await repository.InsertAsync(space, ct).ConfigureAwait(false);

        if (forceSave) await unitOfWork.SaveChangesAsync(ct).ConfigureAwait(false);
    }

    public async Task UpdateAsync(Space space, bool forceSave = true, CancellationToken ct = default)
    {
        await repository.UpdateAsync(space, ct).ConfigureAwait(false);

        if (forceSave) await unitOfWork.SaveChangesAsync(ct).ConfigureAwait(false);
    }

    public async Task DeleteAsync(Space space, bool forceSave = true, CancellationToken ct = default)
    {
        await repository.DeleteAsync(space, ct).ConfigureAwait(false);

        if (forceSave) await unitOfWork.SaveChangesAsync(ct).ConfigureAwait(false);
    }
}
